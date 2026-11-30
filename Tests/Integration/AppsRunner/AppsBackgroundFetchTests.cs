using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Domain.Apps;
using McpServerApps.Background;
using McpServerApps.Egress;
using McpServerApps.Settings;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Shouldly;
using Tests.Integration.Fixtures;
using Tests.Unit;

namespace Tests.Integration.AppsRunner;

// What a background script fetches of the public web: the origins its app was granted, read as text, each
// address judged on every hop. The names and addresses are arranged (ArrangedNetwork), and every dial that
// gets that far reaches a real https server here (ArrangedSite).
[Collection(AppsRunnerCollection.Name)]
public class AppsBackgroundFetchTests(AppsRunnerContainer container) : AppsBackgroundDriver(container)
{
    private const string Shop = "https://shop.example.org";
    private const string Www = "https://www.example.org";
    private static readonly IPAddress _public = IPAddress.Parse("93.184.215.14");
    private static readonly IPAddress _private = IPAddress.Parse("192.168.1.10");

    private ArrangedSite _site = null!;

    [Fact]
    public async Task AScript_TellsWhatAPublicPageSays_WhenItSaysIt()
    {
        var price = "12.50";
        await using var site = await SiteAsync(context => context.Response.WriteAsync(price));
        await using var server = await FetchingAsync(
            $$"""
              const { text } = await apps.fetch('{{Shop}}/price');
              if (Number(text) < 10) await apps.notify({ title: 'Cheaper', body: text });
              """);
        await OnAsync(server);

        await PassAsync(Interval);
        Told().ShouldBeEmpty();
        price = "9.75";
        await PassAsync(Interval);

        Told().ShouldBe([("her-phone", "9.75")]);
    }

    // What it answers, and all that is sent for it: a GET, with nothing kept from before and nothing the
    // script chose.
    [Fact]
    public async Task AFetch_AnswersTheTextAndWhereItCameFrom_AndSendsNothingButTheRequest()
    {
        await using var site = await SiteAsync(context =>
        {
            context.Response.Cookies.Append("kept", "never");
            context.Response.StatusCode = context.Request.Path == "/missing" ? 404 : 200;
            context.Response.ContentType = context.Request.Path == "/latin" ? "text/html; charset=windows-1252" : "application/json";
            return context.Response.Body.WriteAsync(context.Request.Path == "/latin"
                ? CodePagesEncodingProvider.Instance.GetEncoding(1252)!.GetBytes("<p>5 € año</p>")
                : "{\"n\":1}"u8.ToArray()).AsTask();
        });

        var answers = await AnswersAsync([$"'{Shop}/a?q=1#part'", $"'{Shop}/missing'", $"new URL('{Shop}/latin')"]);

        answers.Select(answer => answer["value"]!.ToJsonString(JsonSerializerOptionsRelaxed)).ShouldBe(
        [
            $$"""{"status":200,"contentType":"application/json","text":"{\"n\":1}","url":"{{Shop}}/a?q=1"}""",
            $$"""{"status":404,"contentType":"application/json","text":"{\"n\":1}","url":"{{Shop}}/missing"}""",
            $$"""{"status":200,"contentType":"text/html; charset=windows-1252","text":"<p>5 € año</p>","url":"{{Shop}}/latin"}"""
        ]);
        site.Requests.Select(request => $"{request.Method} {request.Host}{request.Path}")
            .ShouldBe(["GET shop.example.org/a?q=1", "GET shop.example.org/missing", "GET shop.example.org/latin"]);
        site.Requests.SelectMany(request => request.Headers.Keys).Distinct(StringComparer.OrdinalIgnoreCase)
            .Except(["Host", "Accept", "Accept-Encoding", "User-Agent"], StringComparer.OrdinalIgnoreCase).ShouldBeEmpty();
    }

    // Refused before anything is resolved or dialled.
    [Fact]
    public async Task WhatIsNoPlainGetOfAGrantedOrigin_IsRefused_AndNothingIsContacted()
    {
        await using var site = await SiteAsync(context => context.Response.WriteAsync("reached"));
        // Each would be reached, were it asked for.
        foreach (var host in new[] { "elsewhere.example.org", "shop.example.org.evil.example", "sub.shop.example.org" })
        {
            Network.Answer(host, _public);
        }

        var answers = await AnswersAsync(
        [
            "'http://shop.example.org/'", "'ftp://shop.example.org/'", "'/price'", "'not an address'", "undefined", "''",
            "'https://who:secret@shop.example.org/'", $"'{Shop}/' + 'x'.repeat(3000)",
            $"'{Shop}/', {{ method: 'POST', body: 'x' }}", $"'{Shop}/', {{ headers: {{ Cookie: 'a=b' }} }}",
            "'https://elsewhere.example.org/'", "'https://shop.example.org:8443/'", "'https://shop.example.org.evil.example/'",
            "'https://sub.shop.example.org/'", "'https://127.0.0.1/'"
        ], "await call('fetch', { url: 'https://shop.example.org/', method: 'POST' });",
            "await call('fetch', { url: 5 });", "await call('fetch', 'https://shop.example.org/');");

        answers.Select(answer => answer["error"]?["errorCode"]?.GetValue<string>()).ShouldBe(
        [
            .. Enumerable.Repeat("invalid_argument", 10), .. Enumerable.Repeat("permission_denied", 5),
            .. Enumerable.Repeat("invalid_argument", 3)
        ]);
        site.Requests.ShouldBeEmpty();
        Network.Dialled.ShouldBeEmpty();
        new[] { "shop.example.org", "elsewhere.example.org", "shop.example.org.evil.example", "sub.shop.example.org" }
            .Sum(Network.Asked).ShouldBe(0);
    }

    // As the server registers it, with nothing of a test's: it resolves and dials through the dialler, and
    // believes no certificate its machine does not.
    [Fact]
    public async Task AsShipped_AFetchGoesThroughTheDialler_AndTrustsNoTestAuthority()
    {
        await using var site = await SiteAsync(context => context.Response.WriteAsync("reached"));
        Network.Answer("inside.example.org", _private);

        var answers = await AnswersAsync([$"'{Shop}/'", "'https://inside.example.org/'"], shipped: true);

        answers.Select(answer => answer["error"]?["errorCode"]?.GetValue<string>()).ShouldBe(["transient_dependency", "permission_denied"]);
        Network.Dialled.ShouldBe([new IPEndPoint(_public, 443)]);
        site.Requests.ShouldBeEmpty();
    }

    // Each hop is judged as the address asked for was: one granted is followed, and at one that is not,
    // whatever it is, the fetch ends there with nothing at the other end contacted.
    [Fact]
    public async Task EachRedirect_IsJudgedAgain()
    {
        await using var site = await SiteAsync(context =>
        {
            (context.Response.StatusCode, context.Response.Headers.Location) = context.Request.Path.Value switch
            {
                "/relative" => (302, "/landed?a=1"),
                "/across" => (308, $"{Www}/landed"),
                "/away" => (302, "https://elsewhere.example.org/target"),
                "/plain" => (301, "http://shop.example.org/target"),
                "/who" => (302, "https://who:secret@shop.example.org/target"),
                "/inside" => (307, "https://inside.example.org/target"),
                "/loop" => (302, "/loop"),
                "/five" => (302, "/four"),
                "/four" => (302, "/three"),
                "/three" => (302, "/two"),
                "/two" => (302, "/one"),
                "/one" => (302, "/landed"),
                _ => (200, "")
            };
            return context.Response.WriteAsync(context.Request.Path == "/landed" ? "landed" : "moved");
        });
        Network.Answer("inside.example.org", _private);

        var answers = await AnswersAsync(
            [.. new[] { "relative", "across", "five", "away", "plain", "who", "inside", "loop" }.Select(path => $"'{Shop}/{path}'")]);

        answers.Select(answer => answer["value"]?["url"]?.GetValue<string>() ?? answer["error"]!["errorCode"]!.GetValue<string>()).ShouldBe(
        [
            $"{Shop}/landed?a=1", $"{Www}/landed", $"{Shop}/landed",
            "permission_denied", "invalid_argument", "invalid_argument", "permission_denied", "invalid_argument"
        ]);
        answers[0]["value"]!["text"]!.GetValue<string>().ShouldBe("landed");
        site.Requests.ShouldAllBe(request => request.Method == "GET" && !request.Path.Contains("target"));
        site.Requests.Count(request => request.Path == "/loop").ShouldBe(6, "the first and five redirects");
        Network.Asked("elsewhere.example.org").ShouldBe(0);
        Network.Dialled.ShouldAllBe(at => at.Address.Equals(_public));
    }

    // A grant is of a name: what it resolves to is judged each time, and one private address among others
    // refuses them all. The server is held to the name too.
    [Fact]
    public async Task AGrantedOrigin_IsReachedOnlyAtPublicAddresses_AsItself()
    {
        await using var site = await SiteAsync(context => context.Response.WriteAsync("reached"));
        Network.Answer("inside.example.org", _private);
        Network.Answer("mixed.example.org", _public, _private);
        Network.Answer("impostor.example.org", _public);

        var answers = await AnswersAsync(
        [
            "'https://inside.example.org/'", "'https://mixed.example.org/'", "'https://10.0.0.1/'", "'https://nowhere.example.org/'",
            "'https://impostor.example.org/'"
        ]);

        answers.Select(answer => answer["error"]!["errorCode"]!.GetValue<string>()).ShouldBe(
            ["permission_denied", "permission_denied", "permission_denied", "permission_denied", "transient_dependency"]);
        site.Requests.ShouldBeEmpty();
        Network.Dialled.ShouldBe([new IPEndPoint(_public, 443)], "the impostor's alone");
    }

    // Text and JSON alone, so large and no larger as decoded: a small answer that grows is refused as it does.
    [Fact]
    public async Task WhatIsNoText_OrTooLargeDecoded_IsRefused()
    {
        var sent = 0L;
        await using var site = await SiteAsync(async context =>
        {
            context.Response.ContentType = context.Request.Path.Value switch
            {
                "/image" => "image/png",
                "/unsaid" => null,
                "/feed" => "application/atom+xml",
                "/problem" => "application/problem+json; charset=utf-8",
                "/strange" => "text/plain; charset=no-such-charset",
                _ => "text/plain"
            };
            switch (context.Request.Path.Value)
            {
                case "/exact":
                    await context.Response.WriteAsync(new string('x', 1000));
                    break;
                case "/over":
                    await context.Response.WriteAsync(new string('x', 1001));
                    break;
                case "/corrupt":
                    context.Response.Headers.ContentEncoding = "gzip";
                    await context.Response.WriteAsync("this is no gzip at all");
                    break;
                case "/bomb":
                    context.Response.Headers.ContentEncoding = "gzip";
                    using (var small = new MemoryStream())
                    {
                        await using (var gzip = new GZipStream(small, CompressionLevel.SmallestSize, leaveOpen: true))
                        {
                            await gzip.WriteAsync(new byte[10_000_000]);
                        }

                        sent = small.Length;
                        await context.Response.Body.WriteAsync(small.ToArray());
                    }

                    break;
                case "/empty":
                    context.Response.ContentType = null;
                    break;
                default:
                    await context.Response.WriteAsync("short");
                    break;
            }
        });

        var answers = await AnswersAsync(
            [.. new[] { "exact", "feed", "problem", "empty", "over", "bomb", "image", "unsaid", "strange", "corrupt" }.Select(path => $"'{Shop}/{path}'")],
            configure: s => s with { Background = s.Background with { MaxFetchBytes = 1000 } });

        answers.Select(answer => answer["value"]?["text"]?.GetValue<string>().Length.ToString() ?? answer["error"]!["errorCode"]!.GetValue<string>())
            .ShouldBe(["1000", "5", "5", "0", .. Enumerable.Repeat("invalid_argument", 5), "transient_dependency"]);
        answers[4]["error"]!["message"]!.GetValue<string>().ShouldContain("1000 bytes");
        sent.ShouldBeInRange(1, 20_000);
    }

    // A site that stops answering, before its answer or within it, costs its own call and no more.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASiteThatStopsAnswering_IsGivenUpOn_AndTheRunGoesOn(bool withinItsAnswer)
    {
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var site = await SiteAsync(async context =>
        {
            if (withinItsAnswer)
            {
                context.Response.ContentType = "text/plain";
                await context.Response.WriteAsync("some of it");
                await context.Response.Body.FlushAsync();
            }

            asked.TrySetResult();
            await Task.Delay(Timeout.Infinite, context.RequestAborted).ContinueWith(_ => { });
        });
        var patience = TimeSpan.FromSeconds(7);
        await using var server = await FetchingAsync(
            $"const code = await apps.fetch('{Shop}/').catch((error) => `${{error.name}} ${{error.errorCode}}`);\nawait apps.notify({{ title: 'Given up', body: code }});",
            configure: s => s with { Background = s.Background with { FetchTimeout = patience } });
        await OnAsync(server);

        var passing = PassAsync(Interval);
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await Clock.AdvancePastLiveAsync(patience, patience);
        await passing;

        Told().Select(told => told.Body).ShouldBe(["CallError transient_dependency"]);
    }

    // Shared, only the origins an owner approved are fetched, the author's run too, and once approved they are.
    [Fact]
    public async Task ASharedAppsScript_FetchesOnlyWhatIsApproved()
    {
        await using var site = await SiteAsync(context => context.Response.WriteAsync("fetched"));
        await using var server = await FetchingAsync(
            $"await apps.notify({{ title: 'Came', body: await apps.fetch('{Shop}/').then((got) => got.text, (error) => error.errorCode) }});");
        var host = Share(server, new AppReach { Connect = [Www] });
        await TurnOnAsync(server, host, server.SessionFor(AppsServer.Her, host), "her-phone");

        await PassAsync(Interval);
        site.Requests.ShouldBeEmpty();
        Share(server, new AppReach { Connect = [Shop] });
        await PassAsync(Interval);

        Told().Select(told => told.Body).ShouldBe(["permission_denied", "fetched"]);
    }

    [Fact]
    public async Task NothingOfAFetch_IsLogged()
    {
        var logs = new CapturingLoggerProvider(LogLevel.Trace);
        await using var site = await SiteAsync(context =>
        {
            context.Response.StatusCode = context.Request.Path == "/secret-moved" ? 302 : 200;
            context.Response.Headers.Location = "https://inside.example.org/secret-target";
            return context.Response.WriteAsync("secret-content");
        });
        Network.Answer("inside.example.org", _private);

        var answers = await AnswersAsync(
            [$"'{Shop}/secret-page?of=hers'", $"'{Shop}/secret-moved'", "'https://nowhere.example.org/secret-page'", "'https://impostor.example.org/secret'"],
            services: services => services.AddSingleton<ILoggerProvider>(logs));

        answers.Count.ShouldBe(4);
        logs.Messages.ShouldNotBeEmpty();
        logs.Messages.Where(message => message.Contains("secret-") || message.Contains("example.org/")
                                       || message.Contains("nowhere.example.org") || message.Contains("inside.example.org")).ShouldBeEmpty();
    }

    private static readonly System.Text.Json.JsonSerializerOptions JsonSerializerOptionsRelaxed =
        new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private async Task<ArrangedSite> SiteAsync(RequestDelegate answer)
    {
        _site = await ArrangedSite.StartAsync(context =>
        {
            context.Response.ContentType = "text/plain; charset=utf-8";
            return answer(context);
        }, "shop.example.org", "www.example.org");
        Network.Reaches = _site.At;
        Network.Answer("shop.example.org", _public);
        Network.Answer("www.example.org", _public);
        return _site;
    }

    private Task<AppsServer> FetchingAsync(
        string script, Func<AppsSettings, AppsSettings>? configure = null, Action<IServiceCollection>? services = null,
        bool shipped = false) =>
        RunningAsync(script, configure,
            connect:
            [
                Shop, Www, "https://inside.example.org", "https://mixed.example.org", "https://10.0.0.1", "https://nowhere.example.org",
                "https://impostor.example.org"
            ],
            services: registered =>
            {
                if (!shipped)
                {
                    registered.Replace(ServiceDescriptor.Singleton(sp => new ScriptFetches(
                        _site.Trust(ScriptFetches.HandlerOn(sp.GetRequiredService<PublicDialler>())),
                        sp.GetRequiredService<AppsSettings>(), sp.GetRequiredService<TimeProvider>())));
                }

                services?.Invoke(registered);
            });

    // Her app is hers alone: nobody else's approval is in it.
    private static async Task OnAsync(AppsServer server)
    {
        var app = (await server.Store.ListAsync(AppsServer.Her.TenantId, CancellationToken.None)).Single();
        var host = server.Published("freezer", app.Id);
        await TurnOnAsync(server, host, server.SessionFor(AppsServer.Her, host), "her-phone");
    }

    // What the server answered each fetch of one run, in turn: `apps.fetch(…)` of each of these arguments,
    // then whatever else the script says.
    private async Task<IReadOnlyList<JsonNode>> AnswersAsync(
        IReadOnlyList<string> fetches, Func<AppsSettings, AppsSettings>? configure, Action<IServiceCollection>? services,
        bool shipped, params string[] also)
    {
        var lines = fetches.Select(args => $"await apps.fetch({args});").Concat(also).Select(line => $"try {{ {line} }} catch {{}}");
        await using var server = await FetchingAsync(string.Join('\n', lines), configure, services, shipped);
        await OnAsync(server);
        await PassAsync(Interval);
        Runner.Runs.ShouldBe(1);
        return [.. Runner.SentToRunner.Where(sent => sent.Contains("\"type\":\"answer\"")).Select(sent => JsonNode.Parse(sent)!)];
    }

    private Task<IReadOnlyList<JsonNode>> AnswersAsync(IReadOnlyList<string> fetches, params string[] also) =>
        AnswersAsync(fetches, null, null, false, also);

    private Task<IReadOnlyList<JsonNode>> AnswersAsync(
        IReadOnlyList<string> fetches, Func<AppsSettings, AppsSettings>? configure = null, Action<IServiceCollection>? services = null,
        bool shipped = false) =>
        AnswersAsync(fetches, configure, services, shipped, []);
}