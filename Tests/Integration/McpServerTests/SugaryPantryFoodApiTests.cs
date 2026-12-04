using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Domain.Conversations;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.Tools.Sugary.Pantry;
using Infrastructure.Agents;
using Infrastructure.Clients.Channels;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.McpServerTests;

// A food with no barcode, put in the pantry by the model from her words, photos or a clip, as a meal
// is estimated: a turn of the sugary agent on its own model asking for the pantry's format, whose
// numbers fill the new food's sheet — or the reason they could not be given. The agent is played over
// MCP by its own channel connection.
public class SugaryPantryFoodApiTests
{
    private static readonly TimeSpan _wait = TimeSpan.FromSeconds(20);

    private const string Bread =
        """{"understood":true,"name":"Pan de pueblo","unit":"g","carbsPer100g":48,"portionGrams":60,"portionCarbs":null,"note":"Estimated for a rustic white loaf."}""";

    [Fact]
    public async Task ADescribedFood_IsATurnOnTheAgentsOwnModel_InThePantrysFormat_AndItsNumbersReachTheApp()
    {
        await using var server = await SugaryServer.StartAsync();
        var agent = await server.AgentAsync();
        var app = await server.SignedInAsync();

        var answer = app.PostAsync("/api/food-estimates", Form("pan de pueblo de la panadería", language: "es"));
        var turn = await NextTurnAsync(agent);

        turn.ConfigPatch.ShouldBeNull();
        turn.ResponseFormat.ShouldNotBeNull().Name.ShouldBe(PantryFoodSchema.Name);
        JsonElement.DeepEquals(turn.ResponseFormat.Schema, PantryFoodSchema.Format.Schema).ShouldBeTrue();
        turn.Content.ShouldBe(PantryFoodTurn.Text(new PantryFoodInput(0, "pan de pueblo de la panadería", "es")));
        turn.Attachments.ShouldBeNull();

        await ReplyAsync(agent, turn, Bread[..30], Bread[30..]);

        var food = await ReadAsync(await answer);
        food["name"]!.GetValue<string>().ShouldBe("Pan de pueblo");
        food["carbsPer100g"]!.GetValue<double>().ShouldBe(48);
        food["unit"]!.GetValue<string>().ShouldBe("g");
        food["portionGrams"]!.GetValue<double>().ShouldBe(60);
        food["portionCarbs"].ShouldBeNull();
        food["note"]!.GetValue<string>().ShouldBe("Estimated for a rustic white loaf.");
    }

    [Fact]
    public async Task AFoodCountedByThePiece_ReachesTheAppAsThePiecesCarbs()
    {
        await using var server = await SugaryServer.StartAsync();
        var agent = await server.AgentAsync();
        var app = await server.SignedInAsync();

        var answer = app.PostAsync("/api/food-estimates", Form("a croissant from the bakery"));
        await ReplyAsync(agent, await NextTurnAsync(agent),
            """{"understood":true,"name":"Croissant","unit":"g","carbsPer100g":null,"portionGrams":null,"portionCarbs":26,"note":null}""");

        var food = await ReadAsync(await answer);
        food["carbsPer100g"].ShouldBeNull();
        food["portionCarbs"]!.GetValue<double>().ShouldBe(26);
    }

    [Fact]
    public async Task ItsPhotos_ReachTheTurnAsReferences_AndTheTextSaysHowMany()
    {
        await using var server = await SugaryServer.StartAsync();
        var agent = await server.AgentAsync();
        var app = await server.SignedInAsync();
        byte[][] photos = [Photo(3, 2_000), Photo(4, 1_000)];

        var answer = app.PostAsync("/api/food-estimates", Form("", photos));
        var turn = await NextTurnAsync(agent);

        turn.Content.ShouldContain("2 photos of the same food are attached.");
        turn.Attachments.ShouldNotBeNull().Count.ShouldBe(2);
        (await FetchAsync(agent, turn.Attachments[0])).ShouldBe(photos[0]);
        (await FetchAsync(agent, turn.Attachments[1])).ShouldBe(photos[1]);
        await ReplyAsync(agent, turn, Bread);
        (await answer).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    // Read back in WebChat as a meal is, named after her words, on a conversation of its own.
    [Fact]
    public async Task AFoodTurn_AsksForAReviewCopy_NamedAfterHerWords()
    {
        await using var server = await SugaryServer.StartAsync();
        var agent = await server.AgentAsync();
        var app = await server.SignedInAsync();

        var answer = app.PostAsync("/api/food-estimates", Form("bizcocho de yogur casero"));
        var turn = await NextTurnAsync(agent);

        turn.ReviewCopy.ShouldNotBeNull().Title.ShouldBe("Pantry: bizcocho de yogur casero");
        ConversationIdentity.Parse(turn.ConversationId).ShouldNotBeNull();
        await ReplyAsync(agent, turn, Bread);
        (await answer).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task AFoodTurn_ActsForThePersonSignedIn()
    {
        await using var server = await SugaryServer.StartAsync();
        var agent = await server.AgentAsync();

        var answer = server.As(SugaryServer.Him).PostAsync("/api/food-estimates", Form("pan"));
        var turn = await NextTurnAsync(agent);

        turn.Principal.ShouldBe(new Principal("sugary", SugaryServer.Him.UserId, SugaryServer.Him));
        await ReplyAsync(agent, turn, Bread);
        (await answer).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    // What the model could not make one food of is said with its reason, in her language, or with an
    // empty detail for the app to word.
    [Theory]
    [InlineData("\"Eso es una comida entera, no un alimento.\"", "Eso es una comida entera, no un alimento.")]
    [InlineData("null", "")]
    public async Task WhatIsNotOneFood_IsAnsweredNotUnderstood_WithTheReason(string note, string detail)
    {
        await using var server = await SugaryServer.StartAsync();
        var agent = await server.AgentAsync();
        var app = await server.SignedInAsync();

        var answer = app.PostAsync("/api/food-estimates", Form("paella, pan y flan", language: "es"));
        await ReplyAsync(agent, await NextTurnAsync(agent),
            $$"""{"understood":false,"name":null,"unit":"g","carbsPer100g":null,"portionGrams":null,"portionCarbs":null,"note":{{note}}}""");

        var response = await answer;
        response.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        (await DetailAsync(response)).ShouldBe(detail);
    }

    [Fact]
    public async Task AReplyOutsideThePantrysSchema_AnswersTheAppWithAnError()
    {
        await using var server = await SugaryServer.StartAsync();
        var agent = await server.AgentAsync();
        var app = await server.SignedInAsync();

        var answer = app.PostAsync("/api/food-estimates", Form("pan"));
        await ReplyAsync(agent, await NextTurnAsync(agent), "Bread has about 48 g of carbs per 100 g.");

        var response = await answer;
        response.StatusCode.ShouldBe(HttpStatusCode.BadGateway);
        (await DetailAsync(response)).ShouldBeNullOrEmpty();
    }

    [Fact]
    public async Task WithNoAgentListening_TheAppIsToldAtOnce()
    {
        await using var server = await SugaryServer.StartAsync();
        var app = await server.SignedInAsync();

        var response = await app.PostAsync("/api/food-estimates", Form("pan"));

        response.StatusCode.ShouldBe(HttpStatusCode.BadGateway);
        (await DetailAsync(response)).ShouldContain("not connected");
    }

    [Fact]
    public async Task NeitherPhotoNorClipNorWords_IsRefused()
    {
        await using var server = await SugaryServer.StartAsync();
        var app = await server.SignedInAsync();

        var response = await app.PostAsync("/api/food-estimates", Form("  "));

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await DetailAsync(response)).ShouldBe("Add a photo or a clip, or describe the food.");
    }

    // The same rules as a meal's photos, before anything is kept or sent.
    [Fact]
    public async Task APhotoTheModelCannotTake_IsRefusedBeforeItIsSent()
    {
        await using var server = await SugaryServer.StartAsync();
        var app = await server.SignedInAsync();

        var response = await app.PostAsync("/api/food-estimates", Form("", [Photo(1, 10)], mediaType: "image/heic"));

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await DetailAsync(response)).ShouldBe("Photos must be JPEG, PNG or WebP.");
        StoredFiles(server).ShouldBeEmpty();
    }

    [Fact]
    public async Task AModelThatCannotSee_HasAPhotographedFoodRefused_InAFoodsWords()
    {
        await using var server = await SugaryServer.StartAsync();
        var agent = await server.AgentAsync();
        AgentCatalogEntry[] registered = [new("sugary", "Sugary", null, "google/gemini-3.8-flash", DefaultModelAttachmentKinds: [])];
        await agent.RegisterAgentsAsync(registered, CancellationToken.None);
        server.HouseholdRuns(registered);
        var app = await server.SignedInAsync();

        var response = await app.PostAsync("/api/food-estimates", Form("", [Photo(1, 10)]));

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await DetailAsync(response)).ShouldBe(
            "google/gemini-3.8-flash cannot read photos, so this food cannot be estimated from them. " +
            "Describe it in words instead, or type its numbers in.");
        StoredFiles(server).ShouldBeEmpty();
    }

    // A filmed food goes as a meal's clip does: made small, with its stills named.
    [SkippableFact]
    public async Task AFilmedFood_ReachesTheTurnAsAClipWithItsStills()
    {
        Skip.If(TestClips.Missing is not null, TestClips.Missing);
        await using var server = await SugaryServer.StartAsync();
        var agent = await server.AgentAsync();
        var app = await server.SignedInAsync();

        var answer = app.PostAsync("/api/food-estimates", Form("", clip: await TestClips.Silent()));
        using var cts = new CancellationTokenSource(SugaryClipApiTests._wait);
        var turn = await agent.Messages.FirstAsync(cts.Token);

        turn.Content.ShouldContain("A video of the food is attached.");
        turn.Attachments.ShouldNotBeNull().ShouldContain(a => a.MediaType == "video/mp4");
        await ReplyAsync(agent, turn, Bread);
        (await answer).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    // What the app does with the numbers: her food, kept as the model's estimate until she changes them.
    [Fact]
    public async Task AnEstimatedFood_SavedToThePantry_IsKeptAsAnEstimate()
    {
        await using var server = await SugaryServer.StartAsync();
        var app = await server.SignedInAsync();

        var saved = await app.PostAsJsonAsync("/api/foods", new JsonObject
        {
            ["name"] = "Pan de pueblo", ["carbsPer100g"] = 48, ["unit"] = "g", ["portionGrams"] = 60,
            ["portionCarbs"] = null, ["barcode"] = null, ["source"] = "estimate"
        });

        saved.StatusCode.ShouldBe(HttpStatusCode.Created, await saved.Content.ReadAsStringAsync());
        var id = (await saved.Content.ReadFromJsonAsync<JsonNode>())!["id"]!.GetValue<string>();
        (await server.QueryAsync($"select source from foods where food_id = '{id}'"))
            .Single()!.AsArray().Single()!.ToString().ShouldBe("estimate");
    }

    private static async Task<JsonNode> ReadAsync(HttpResponseMessage response)
    {
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<JsonNode>())!;
    }

    // The app's form, as Sugary.Client's api.estimateFood builds it.
    private static MultipartFormDataContent Form(
        string description, IReadOnlyList<byte[]>? photos = null, string language = "en", string mediaType = "image/jpeg",
        byte[]? clip = null)
    {
        var form = new MultipartFormDataContent
        {
            { new StringContent(description), "description" },
            { new StringContent(language), "language" }
        };
        foreach (var (photo, index) in (photos ?? []).Select((p, i) => (p, i)))
        {
            var part = new ByteArrayContent(photo);
            part.Headers.ContentType = new MediaTypeHeaderValue(mediaType);
            form.Add(part, "photos", $"food-{index}.jpg");
        }

        if (clip is not null)
        {
            var part = new ByteArrayContent(clip);
            part.Headers.ContentType = new MediaTypeHeaderValue("video/mp4");
            form.Add(part, "clip", "food.mp4");
        }

        return form;
    }

    private static byte[] Photo(byte seed, int length) =>
        [.. Enumerable.Range(0, length).Select(i => (byte)(i * 31 + seed))];

    private static IReadOnlyList<string> StoredFiles(SugaryServer server) =>
        Directory.Exists(server.Settings.Uploads.StoragePath)
            ? Directory.GetFiles(server.Settings.Uploads.StoragePath, "*", SearchOption.AllDirectories)
            : [];

    private static Task<byte[]?> FetchAsync(McpChannelConnection agent, AttachmentReference reference) =>
        new ChannelAttachmentSource([agent]).FetchAsync("sugary", null, reference.Id, null, CancellationToken.None);

    private static async Task<ChannelMessage> NextTurnAsync(McpChannelConnection agent)
    {
        using var cts = new CancellationTokenSource(_wait);
        return await agent.Messages.FirstAsync(cts.Token);
    }

    private static async Task ReplyAsync(McpChannelConnection agent, ChannelMessage turn, params string[] chunks)
    {
        foreach (var chunk in chunks)
        {
            await agent.SendReplyAsync(Reply(turn, ReplyContentType.Text, chunk), CancellationToken.None);
        }

        await agent.SendReplyAsync(Reply(turn, ReplyContentType.StreamComplete, "", isComplete: true), CancellationToken.None);
    }

    private static SendReplyParams Reply(ChannelMessage turn, ReplyContentType type, string content, bool isComplete = false) => new()
    {
        ConversationId = turn.ConversationId,
        Content = content,
        ContentType = type,
        IsComplete = isComplete,
        MessageId = "resp_1",
        TurnKey = turn.TurnKey,
        AgentInitiated = false
    };

    private static async Task<string> DetailAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<JsonNode>())!["detail"]?.GetValue<string>() ?? "";
}