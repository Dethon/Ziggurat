using System.Text.Json;
using System.Text.RegularExpressions;
using Domain.DTOs.Metrics;
using Domain.DTOs.Metrics.Enums;
using Microsoft.Playwright;
using Shouldly;
using StackExchange.Redis;
using Tests.E2E.Fixtures;

namespace Tests.E2E.Dashboard;

// The overview as it opens, as what the services publish reaches it without a refresh, and every link in
// the sidebar from it: one page, since each boots the whole app.
[Collection("DashboardE2E")]
[Trait("Category", "E2E")]
public class DashboardOverviewE2ETests(DashboardE2EFixture fixture)
{
    private static readonly (string Href, string Title)[] _pages =
    [
        ("/tokens", "Token Usage"),
        ("/tools", "Tool Calls"),
        ("/errors", "Errors"),
        ("/schedules", "Schedule Executions"),
        ("/memory", "Memory"),
        ("/latency", "Latency"),
        ("/voice", "Voice")
    ];

    private static readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    // Nine seconds from the wake word, most of them the person's own words, and an error that is no tool's.
    private static readonly MetricEvent[] _heardAfterASpokenTurn =
    [
        new VoiceEvent { Metric = VoiceMetric.WakeToFirstAudioMs, DurationMs = 9000 },
        new VoiceEvent { Metric = VoiceMetric.SpeechEndToFirstAudioMs, DurationMs = 1234 },
        new ErrorEvent { Service = "voice", ErrorType = "TimeoutException", Message = "no answer" }
    ];

    private static async Task<long> FigureAsync(IPage page, string label) => long.Parse(Regex.Replace(
        await page.Locator(".kpi-card").Filter(new LocatorFilterOptions { HasText = label }).Locator(".kpi-value").InnerTextAsync(),
        "[^0-9]", ""));

    [Fact]
    public async Task TheOverview_ShowsItsFiguresHealthAndConnection_WhatIsPublishedArrivesWithoutARefresh_AndEverySidebarLinkOpensItsPage()
    {
        var page = await fixture.CreatePageAsync();
        await page.GotoAsync(fixture.DashboardUrl, new PageGotoOptions { WaitUntil = WaitUntilState.NetworkIdle });

        // Network idle is the WebAssembly loaded, not the overview drawn: under load the first
        // render lands after it, beside a second suite past the default twenty seconds.
        var kpiCards = page.Locator(".kpi-card");
        await Assertions.Expect(kpiCards).ToHaveCountAsync(7, new LocatorAssertionsToHaveCountOptions { Timeout = 60_000 });

        var labels = await kpiCards.Locator(".kpi-label").AllTextContentsAsync();
        labels.ShouldContain("Input Tokens");
        labels.ShouldContain("Output Tokens");
        labels.ShouldContain("Cost");
        labels.ShouldContain("Tool Calls");
        labels.ShouldContain("Errors");

        // The shortest window is the last twenty-four hours, never a calendar "Today".
        var timePills = page.Locator(".page-header .pill");
        (await timePills.AllTextContentsAsync()).Select(t => t.Trim()).ShouldBe(["24h", "7d", "30d"]);
        (await page.Locator(".health-grid").CountAsync()).ShouldBeGreaterThan(0);

        await PageHistory.ExplainingAsync(page, () =>
            page.Locator(".connection-status.live").WaitForAsync(new LocatorWaitForOptions { Timeout = 30_000 }));
        var inputTokens = page.Locator(".kpi-card").Filter(new LocatorFilterOptions { HasText = "Input Tokens" }).Locator(".kpi-value");
        var before = await inputTokens.TextContentAsync();
        var service = page.Locator(".health-grid .health-name").Filter(new LocatorFilterOptions { HasText = "e2e-test-service" });

        // Live once its connection says so, which is before the hub has subscribed it: what is published
        // before that reaches nobody, so it is published again until the page shows it.
        await using var redis = await ConnectionMultiplexer.ConnectAsync(fixture.RedisConnectionString);
        var subscriber = redis.GetSubscriber();
        var channel = RedisChannel.Literal("metrics:events");
        await Eventually.Until(async () =>
        {
            await subscriber.PublishAsync(channel, JsonSerializer.Serialize<MetricEvent>(new TokenUsageEvent
            {
                Sender = "e2e-test", Model = "test-model", InputTokens = 1000, OutputTokens = 500, Cost = 0.01m,
                AgentId = "test-agent"
            }, _jsonOptions));
            await subscriber.PublishAsync(channel, JsonSerializer.Serialize<MetricEvent>(
                new HeartbeatEvent { Service = "e2e-test-service", AgentId = "test-agent" }, _jsonOptions));
            await Task.WhenAll(_heardAfterASpokenTurn.Select(evt =>
                subscriber.PublishAsync(channel, JsonSerializer.Serialize(evt, _jsonOptions))));
            await Task.Delay(500);
            return await inputTokens.TextContentAsync() != before && await service.CountAsync() > 0
                && await FigureAsync(page, "Median voice latency") > 0;
        }, "the published figures and heartbeat to reach the page");

        // As the Errors and Voice pages count them: an error no tool made, and the wait without the speaking.
        (await FigureAsync(page, "Errors")).ShouldBeGreaterThan(0);
        (await FigureAsync(page, "Median voice latency")).ShouldBe(1234);

        // The sidebar comes from MainLayout, there since the overview was drawn.
        foreach (var (href, title) in _pages)
        {
            await page.Locator($"nav.sidebar a[href='{href}']").ClickAsync();

            await Assertions.Expect(page).ToHaveURLAsync(new Regex($"{Regex.Escape(href)}$"), new PageAssertionsToHaveURLOptions { Timeout = 30_000 });
            await Assertions.Expect(page.Locator("h2")).ToContainTextAsync(title);
        }
    }
}