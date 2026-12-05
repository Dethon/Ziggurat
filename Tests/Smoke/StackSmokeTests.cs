using System.Net;
using System.Text.Json;
using Domain.DTOs.Admin;
using Domain.DTOs.Metrics;
using Microsoft.Playwright;
using Shouldly;
using Tests.E2E.Fixtures;
using Tests.E2E.WebChat;

namespace Tests.Smoke;

// What the deployment's compose file, its Caddyfile and the tenant kit promise, asked of a stack running
// them (scripts/smoke-stack.sh up, then test; the test-tiers skill). The conformance tests read the
// files; these ask the running thing. Off unless ZIGGURAT_SMOKE=1.
//   StackSmokeTests.cs              the shared browser, dashboard and admin API helpers
//   StackSmokeTests.Proxy.cs        who gets past Caddy, what is published, which identity an app believes
//   StackSmokeTests.Tunnels.cs      the kit's servers, reached through their tunnels alone
//   StackSmokeTests.ForgedCalls.cs  a forged tool call, refused by every server and kit server
//   StackSmokeTests.Home.cs         the home household the migration made: its agents, replies and schedules
//   StackSmokeTests.Households.cs   a household onboarded end to end: keys, vault, Lemonade box, voice
[Trait("Category", "Smoke")]
public sealed partial class StackSmokeTests(SmokeStack stack) : IClassFixture<SmokeStack>
{
    private const string SomebodyElse = "91eb477ecd34251c52fd4493523a0334";
    private const string ProtocolVersion = "2026-07-28";

    // The schedule scripts/smoke-stack.sh up writes as it was kept before households.
    private const string BeforeHouseholds = "smoke-before-households";
    private const string WrittenInATopic = "smoke-written-in-a-topic";

    // The script started them before the tests were built, so this checks they came up.
    private async Task KitConnectedAsync() =>
        await Eventually.Until(async () => SmokeStack.KitServers.All((await stack.ConnectedKitServersAsync()).Contains),
            $"the kit's {string.Join(", ", SmokeStack.KitServers)} connected through their tunnels");

    // The kit's vault on this machine (TenantKit/docker-compose.override.smoke.yml).
    private static string KitVault =>
        Path.Combine(TestHelpers.FindSolutionRoot(), "DockerCompose", "volumes", "smoke", "kit", "vault");

    // What the kit's machine publishes through its outpost.
    private static string KitMachine =>
        Path.Combine(TestHelpers.FindSolutionRoot(), "DockerCompose", "volumes", "smoke", "kit", "machine");

    // The second household's vault beside it (`scripts/smoke-stack.sh household-vault`).
    private static string HouseholdVault =>
        Path.Combine(TestHelpers.FindSolutionRoot(), "DockerCompose", "volumes", "smoke", "kit", "household-vault");

    // On a fresh topic of the agent named (or whichever the client selects), as the member unless
    // another session is given.
    private async Task InChatAsync(string? agent, Func<IPage, Task> converse, string? session = null)
    {
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
        {
            Headless = Environment.GetEnvironmentVariable("PLAYWRIGHT_HEADLESS") != "false",
            Args = [$"--host-resolver-rules={string.Join(',', stack.Hosts.Select(h => $"MAP {h} 127.0.0.1"))}"]
        });
        var context = await browser.NewContextAsync(new BrowserNewContextOptions { IgnoreHTTPSErrors = true });
        await context.AddCookiesAsync(
        [
            new Microsoft.Playwright.Cookie
            {
                Name = "ziggurat_session", Value = session ?? stack.MemberSession, Domain = stack.MainHost, Path = "/",
                Secure = true, HttpOnly = true
            }
        ]);
        var page = await context.NewPageAsync();

        await WebChatE2ETests.GotoWebChatAsync(page, $"https://{stack.MainHost}/");
        await WebChatE2ETests.SelectAgentAsync(page);
        if (agent is not null)
        {
            await WebChatE2ETests.ClickThroughApprovalsAsync(
                page, page.Locator(".agent-seg", new PageLocatorOptions { HasText = agent }));
            await Assertions.Expect(page.Locator(".agent-seg.on", new PageLocatorOptions { HasText = agent }))
                .ToBeVisibleAsync();
        }

        await converse(page);
    }

    // An Enter pressed while a reply still streams is dropped, so the message is sent once the composer
    // can send it, and seen to leave the box.
    private static async Task SayAsync(IPage page, string message)
    {
        var input = page.Locator("textarea.chat-input");
        await input.FillAsync(message);
        await Assertions.Expect(page.Locator("[data-testid=composer-send]"))
            .ToBeEnabledAsync(new LocatorAssertionsToBeEnabledOptions { Timeout = 180_000 });
        await input.PressAsync("Enter");
        await Assertions.Expect(input).ToHaveValueAsync("", new LocatorAssertionsToHaveValueOptions { Timeout = 30_000 });
    }

    // Under a scope (a household's id, or the deployment's own), asked through the proxy as the operator.
    private async Task<IReadOnlyList<TokenUsageEvent>> UsageAsync(string scope, DateTimeOffset since)
    {
        var response = await SendAsync(HttpMethod.Get, stack.DashboardHost,
            $"/api/metrics/tokens?household={scope}&from={since.UtcDateTime:yyyy-MM-dd}", stack.OperatorSession);
        response.EnsureSuccessStatusCode();
        var events = JsonSerializer.Deserialize<List<TokenUsageEvent>>(
            await response.Content.ReadAsStringAsync(), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        return [.. events.Where(e => e.Timestamp >= since)];
    }

    private async Task<IReadOnlyList<ErrorEvent>> ErrorsAsync(string scope, DateTimeOffset since)
    {
        var response = await SendAsync(HttpMethod.Get, stack.DashboardHost,
            $"/api/metrics/errors/range?household={scope}&from={since.UtcDateTime:yyyy-MM-dd}", stack.OperatorSession);
        response.EnsureSuccessStatusCode();
        var events = JsonSerializer.Deserialize<List<ErrorEvent>>(
            await response.Content.ReadAsStringAsync(), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        return [.. events.Where(e => e.Timestamp >= since)];
    }

    // A refusal fails the test with its status and AdminRefusal, which never carries a value sent.
    private async Task<T> AdminAsync<T>(HttpMethod method, string host, string path, string session, object body)
    {
        var request = stack.Request(method, host, path, session);
        request.Headers.Add(AdminProtocol.RequestHeader, AdminProtocol.RequestHeaderValue);
        request.Headers.Add("Accept", "application/json");
        request.Content = JsonContent.Create(body, body.GetType(), options: _adminJson);
        using var response = await stack.Http.SendAsync(request);
        var answer = await response.Content.ReadAsStringAsync();
        response.IsSuccessStatusCode.ShouldBeTrue($"{method} {path} answered {(int)response.StatusCode}: {answer}");
        return JsonSerializer.Deserialize<T>(answer, _adminJson)!;
    }

    private async Task<(HttpStatusCode Status, string Answer)> AdminRawAsync(
        HttpMethod method, string host, string path, string session, object body)
    {
        var request = stack.Request(method, host, path, session);
        request.Headers.Add(AdminProtocol.RequestHeader, AdminProtocol.RequestHeaderValue);
        request.Headers.Add("Accept", "application/json");
        request.Content = JsonContent.Create(body, body.GetType(), options: _adminJson);
        using var response = await stack.Http.SendAsync(request);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private async Task<T> AdminReadAsync<T>(string host, string path, string session)
    {
        var request = stack.Request(HttpMethod.Get, host, path, session);
        request.Headers.Add(AdminProtocol.RequestHeader, AdminProtocol.RequestHeaderValue);
        request.Headers.Add("Accept", "application/json");
        using var response = await stack.Http.SendAsync(request);
        var answer = await response.Content.ReadAsStringAsync();
        response.IsSuccessStatusCode.ShouldBeTrue($"GET {path} answered {(int)response.StatusCode}: {answer}");
        return JsonSerializer.Deserialize<T>(answer, _adminJson)!;
    }

    private static readonly JsonSerializerOptions _adminJson = new(JsonSerializerDefaults.Web);

    private Task<HttpResponseMessage> SendAsync(
        HttpMethod method, string host, string path, string? session = null, string? accept = null)
    {
        var request = stack.Request(method, host, path, session);
        if (accept is not null)
        {
            request.Headers.Add("Accept", accept);
        }

        return stack.Http.SendAsync(request);
    }
}