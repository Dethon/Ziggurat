using System.Net;
using System.Text.Json.Nodes;
using Domain.Apps;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.Tools;
using Infrastructure.Clients.Channels;
using Mcp.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.McpServerTests;

public sealed partial class AppsAsksTests
{
    // Fetched as the agent signs a turn's calls: anyone of the household on the ask's conversation is handed
    // them; another conversation, another household or a call for nobody nothing.
    [Fact]
    public async Task AnAsksImages_AreNamedOnTheMessage_AsTheirBytesAre_AndFetchedForTheAppsHouseholdAlone()
    {
        var host = _apps.Published("glucose", _id);
        byte[] plate = Png(1), side = Jpeg(2);

        var answer = _apps.AskWithImagesAsync(host, """{"text":"What is on the plate?"}""",
            [("plate.png", "image/png", plate), ("side.jpg", "application/octet-stream", side)],
            _apps.SessionFor(AppsServer.Her, host));
        var turn = await NextTurnAsync(_agent);

        turn.Content.ShouldBe("What is on the plate?");
        var images = turn.Attachments.ShouldNotBeNull();
        images.Select(a => (a.FileName, a.MediaType, a.SizeBytes))
            .ShouldBe([("plate.png", "image/png", plate.Length), ("side.jpg", "image/jpeg", side.Length)]);
        (await FetchAsync(images[0], turn, AppsServer.Her)).ShouldBe(plate);
        (await FetchAsync(images[1], turn, AppsServer.Him)).ShouldBe(side);
        (await FetchAsync(images[0], turn, AppsServer.Neighbour)).ShouldBeNull();
        (await FetchAsync(_agent, images[0], turn with { ConversationId = $"{turn.ConversationId}-other" }, AppsServer.Her))
            .ShouldBeNull();
        (await _agent.FetchAttachmentAsync(images[0].Id, null, CancellationToken.None)).ShouldBeNull();
        await ReplyAsync(turn, "Rice and an egg.");
        using var response = await answer;
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
    }

    // Refused whole, so the app's whole cap is still there for the ask it sends next.
    [Theory]
    [InlineData("too large", "each image is at most 5242880 bytes")]
    [InlineData("a stray field", "one ask field")]
    [InlineData("an ask with an unknown field", "unknown field 'stream'")]
    public async Task AnAsksImagesPastTheLimits_AreRefusedBeforeAnyTurn_KeepingAndCountingNothing(string what, string words)
    {
        await using var apps = await CappedAsync(1, new FakeTimeProvider(_capStart));
        var agent = await apps.AgentAsync();
        var host = apps.Published("glucose", await InstructedAppAsync(apps));
        var session = apps.SessionFor(AppsServer.Her, host);
        var form = new MultipartFormDataContent();
        form.Add(new StringContent(what == "an ask with an unknown field"
            ? """{"text":"What is this?","stream":true}"""
            : """{"text":"What is this?"}"""), AppAsks.AskField);

        if (what == "a stray field")
        {
            form.Add(new StringContent("Hi"), "text");
        }

        byte[] image = what == "too large" ? [.. Png(1), .. new byte[apps.Settings.Asks.MaxImageBytes]] : Png(1);
        form.Add(new ByteArrayContent(image), AppAsks.FilesField, "photo.png");

        using var response = await apps.PostAsync(host, AppAsks.OriginPath, form, session);

        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest, body);
        var envelope = JsonNode.Parse(body)!;
        envelope["errorCode"]!.GetValue<string>().ShouldBe(ToolError.Codes.InvalidArgument);
        envelope["message"]!.GetValue<string>().ShouldContain(words);
        await NothingAskedAsync(agent);
        StoredUploads(apps).ShouldBeEmpty();
        await AnsweredAsync(apps, agent, host, session);
    }

    // It reached no model, so nothing will hydrate its images within the retention: a page retrying through
    // an outage fills no volume.
    [Fact]
    public async Task AnAskNobodyIsListeningFor_KeepsNoneOfItsImages()
    {
        await using var apps = await AppsServer.StartAsync();
        var host = apps.Published("glucose", await InstructedAppAsync(apps));

        using var response = await apps.AskWithImagesAsync(host, """{"text":"What is this?"}""",
            [("plate.png", "image/png", Png(1))], apps.SessionFor(AppsServer.Her, host));

        response.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        StoredUploads(apps).ShouldBeEmpty();
    }

    // The agent was listening and was never sent it: the app's whole cap is still there for its next ask, and
    // neither the image kept before the one that failed nor what was written of that one stays on the volume.
    [Fact]
    public async Task AnAskOneOfWhoseImagesCannotBeKept_SpendsNothing()
    {
        await using var apps = await KeepingAsync((_, stored) =>
        {
            if (stored == 2)
            {
                throw new IOException("No space left on device");
            }
        });
        var agent = await apps.AgentAsync();
        var host = apps.Published("glucose", await InstructedAppAsync(apps));
        var session = apps.SessionFor(AppsServer.Her, host);

        using var response = await apps.AskWithImagesAsync(host, """{"text":"What is this?"}""",
            [("plate.png", "image/png", Png(1)), ("side.png", "image/png", Png(2))], session);

        response.StatusCode.ShouldBe(HttpStatusCode.InternalServerError);
        await NothingAskedAsync(agent);
        StoredUploads(apps).ShouldBeEmpty();
        await AnsweredAsync(apps, agent, host, session);
    }

    // The store's clock is read between an image's bytes and its description, and here waits until the page has gone.
    [Fact]
    public async Task AnAskWhosePageLeavesWhileItsImagesAreKept_SpendsNothing()
    {
        var keeping = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var apps = await KeepingAsync((request, stored) =>
        {
            if (stored == 2)
            {
                keeping.SetResult();
                request.RequestAborted.WaitHandle.WaitOne(TimeSpan.FromSeconds(60)).ShouldBeTrue();
            }
        });
        var agent = await apps.AgentAsync();
        var host = apps.Published("glucose", await InstructedAppAsync(apps));
        var session = apps.SessionFor(AppsServer.Her, host);
        using var page = new CancellationTokenSource();

        var asked = apps.AskWithImagesAsync(host, """{"text":"What is this?"}""",
            [("plate.png", "image/png", Png(1)), ("side.png", "image/png", Png(2))], session, page.Token);
        await keeping.Task;
        await page.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(() => asked);
        await Eventually.Until(() => StoredUploads(apps).Count == 0, "the images of an ask never sent to go");
        await NothingAskedAsync(agent);
        await AnsweredAsync(apps, agent, host, session);
    }

    // A server whose apps ask once a day, told as each image is being kept: the request, and how many it is.
    private static Task<AppsServer> KeepingAsync(Action<HttpContext, int> keeping) =>
        AppsServer.StartAsync(
            settings => settings with { Asks = settings.Asks with { DailyCap = 1 } },
            services => services
                .AddHttpContextAccessor()
                .AddSingleton(sp => ActivatorUtilities.CreateInstance<UploadStore>(
                    sp, new KeepingClock(sp.GetRequiredService<IHttpContextAccessor>(), keeping))));

    private sealed class KeepingClock(IHttpContextAccessor requests, Action<HttpContext, int> keeping) : TimeProvider
    {
        private int _stored;

        public override DateTimeOffset GetUtcNow()
        {
            if (requests.HttpContext is { } request)
            {
                keeping(request, Interlocked.Increment(ref _stored));
            }

            return base.GetUtcNow();
        }
    }

    // Where the upload store keeps an ask's images: on the apps volume, beside the households.
    private static IReadOnlyList<string> StoredUploads(AppsServer apps)
    {
        var uploads = Path.Combine(apps.Settings.StoragePath, ".uploads");
        return Directory.Exists(uploads) ? Directory.GetFiles(uploads, "*", SearchOption.AllDirectories) : [];
    }

    private static byte[] Png(byte seed) => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, seed, seed];

    private static byte[] Jpeg(byte seed) => [0xFF, 0xD8, 0xFF, 0xE0, seed, seed];

    private Task<byte[]?> FetchAsync(AttachmentReference image, ChannelMessage turn, Account person) =>
        FetchAsync(_agent, image, turn, person);

    private static Task<byte[]?> FetchAsync(McpChannelConnection agent, AttachmentReference image, ChannelMessage turn, Account person) =>
        AskTurns.FetchAsync(agent, image, turn, person);
}