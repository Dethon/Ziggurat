using System.Text.Json;
using System.Text.RegularExpressions;
using Domain.DTOs.Metrics;
using Domain.DTOs.Metrics.Enums;
using Microsoft.Playwright;
using Shouldly;
using Tests.E2E.Fixtures;

namespace Tests.E2E.Dashboard;

// A headline figure is always read whole. A month's input tokens reach the billions, and the card
// cut the number off with an ellipsis at every width its column was narrow.
[Collection("DashboardE2E")]
[Trait("Category", "E2E")]
public class DashboardKpiE2ETests(DashboardE2EFixture fixture)
{
    // Measured with a range rather than scrollWidth, which rounds a fraction of a pixel away.
    private const string Figures = """
        () => [...document.querySelectorAll('.kpi-value')].map(el => {
            const text = document.createRange();
            text.selectNodeContents(el);
            return {
                value: el.textContent,
                cut: text.getBoundingClientRect().width > el.getBoundingClientRect().width + 0.5
            };
        })
        """;

    private static readonly JsonSerializerOptions _wire = new(JsonSerializerDefaults.Web);

    // The phone, the tablet rail, and desktop columns from the narrowest to the widest.
    private static readonly int[] _widths = [320, 390, 769, 1000, 1101, 1280, 1440, 1920];

    // The reads are answered on this page alone: billions published into the stack's own totals would
    // be in every other test's figures.
    [Fact]
    public async Task EveryFigure_IsShownWholeAtEveryWidth()
    {
        var page = await fixture.CreatePageAsync();
        var tokens = Enumerable.Range(0, 60)
            .Select(_ => new TokenUsageEvent
            {
                Sender = "e2e", Model = "e2e-model", InputTokens = 2_088_888_888, OutputTokens = 20_888_888,
                Cost = 888.88m, Timestamp = DateTimeOffset.UtcNow
            })
            .ToList();
        await AnswerAsync(page, "summary", new
        {
            InputTokens = tokens.Sum(e => (long)e.InputTokens),
            OutputTokens = tokens.Sum(e => (long)e.OutputTokens),
            Cost = tokens.Sum(e => e.Cost)
        });
        await AnswerAsync(page, "tokens", tokens);
        await AnswerAsync(page, "latency", new[]
        {
            new LatencyEvent { Stage = LatencyStage.MemoryEmbedding, DurationMs = 88_888_888, Timestamp = DateTimeOffset.UtcNow }
        });

        await page.GotoAsync(fixture.DashboardUrl);
        var cut = new List<string>();
        foreach (var (path, label, expected) in new[]
                 {
                     ("/", "Input Tokens", "125333333280"),
                     ("/tokens", "Input Tokens", "125333333280"),
                     ("/latency", "p50 (all stages)", "88888888")
                 })
        {
            if (path != "/")
            {
                await page.EvaluateAsync("path => Blazor.navigateTo(path)", path);
                await Assertions.Expect(page).ToHaveURLAsync(new Regex($"{Regex.Escape(path)}$"), new PageAssertionsToHaveURLOptions { Timeout = 30_000 });
            }

            // Every digit, whatever the browser's locale puts between them.
            await Assertions.Expect(page.Locator(".kpi-card").Filter(new LocatorFilterOptions { HasText = label })
                    .Locator(".kpi-value"))
                .ToHaveTextAsync(new Regex($"^{string.Join("\\D?", expected.ToCharArray())}\\D*$"),
                    new LocatorAssertionsToHaveTextOptions { Timeout = 60_000 });

            foreach (var width in _widths)
            {
                await page.SetViewportSizeAsync(width, 900);
                cut.AddRange((await page.EvaluateAsync<Figure[]>(Figures))
                    .Where(figure => figure.Cut)
                    .Select(figure => $"{path} at {width}px: {figure.Value}"));
            }
        }

        cut.ShouldBeEmpty();
    }

    private static Task AnswerAsync<T>(IPage page, string read, T answer) =>
        page.RouteAsync(new Regex($@"/api/metrics/{read}\?"), route => route.FulfillAsync(new RouteFulfillOptions
        {
            ContentType = "application/json",
            Body = JsonSerializer.Serialize(answer, _wire)
        }));

    private sealed class Figure
    {
        public string Value { get; set; } = "";
        public bool Cut { get; set; }
    }
}