using Domain.Contracts;
using Domain.Tools.Web;
using Moq;
using Shouldly;

namespace Tests.Unit.Domain.Tools.Web;

public class WebSearchToolTests
{
    private readonly Mock<IWebSearchClient> _client = new();
    private readonly TestableWebSearchTool _tool;

    public WebSearchToolTests()
    {
        _tool = new TestableWebSearchTool(_client.Object);
    }

    private void StubResults(params WebSearchResultItem[] items)
    {
        _client.Setup(c => c.SearchAsync(It.IsAny<WebSearchQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((WebSearchQuery q, CancellationToken _) =>
                new WebSearchResult(q.Query, items.Length, items, "brave", 0.1));
    }

    // The note is read at the moment the excerpts are, which is where it moves a model: the same rule
    // as prose in the browsing prompt was tried and measurably changed nothing. It has both halves, since
    // an excerpt is the page as it was last crawled: right for what stays, a day or a year late for what changes.
    [Fact]
    public async Task RunAsync_WithResults_GivesTheExcerpts_AndSaysWhenOneIsEnough()
    {
        StubResults(new WebSearchResultItem(
            "La Torre de los Vencejos", "https://example.test/torre",
            ["Se levantó en 1562", "Tiene 187 escalones"], "example.test", null));

        var result = await _tool.TestRun("torre de los vencejos", CancellationToken.None);

        result["status"]!.GetValue<string>().ShouldBe("success");
        result["results"]!.AsArray()[0]!["excerpts"]!.AsArray().Select(excerpt => excerpt!.GetValue<string>())
            .ShouldBe(["Se levantó en 1562", "Tiene 187 escalones"]);
        var note = result["note"]!.GetValue<string>();
        note.ShouldContain("answer from it");
        note.ShouldContain("changes");
        note.ShouldContain("web_browse");
    }

    [Theory]
    [InlineData("NOOP")]
    [InlineData("  noop ")]
    public async Task RunAsync_ANoopQuery_AnswersWithoutSearching(string query)
    {
        // The model sometimes opens a turn with web_search {"query":"noop"} and then does the
        // real work — clearing its throat. The eval's checks already ignore exactly this query;
        // the tool answers it without paying the search API, so the tic costs one round trip
        // instead of a billed call. Same definition as ScenarioChecks.IsWarmUpProbe.
        var result = await _tool.TestRun(query, CancellationToken.None);

        result["status"]!.GetValue<string>().ShouldBe("noop");
        result["results"]!.AsArray().ShouldBeEmpty();
        result["message"]!.GetValue<string>().ShouldContain("No search was performed");
        _client.Verify(c => c.SearchAsync(
            It.IsAny<WebSearchQuery>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // A quoted query asks for the exact words, and a third of production's quoted searches found
    // nothing where none without quotes did: the same words were then searched again, reworded, a turn
    // of the model each time. The filters stand, since they were asked for apart from the words.
    [Fact]
    public async Task RunAsync_WhenTheQuotedWordsMatchNothing_SearchesThemWithoutTheQuotes_AndSaysSo()
    {
        List<WebSearchQuery> asked = [];
        var found = new WebSearchResultItem("Horarios", "https://example.test/h", ["Abre a las diez"], "example.test", null);
        _client.Setup(c => c.SearchAsync(Capture.In(asked), It.IsAny<CancellationToken>()))
            .ReturnsAsync((WebSearchQuery q, CancellationToken _) => q.Query.Contains('"')
                ? new WebSearchResult(q.Query, 0, [], "brave", 0.1)
                : new WebSearchResult(q.Query, 1, [found], "brave", 0.1));

        var result = await _tool.TestRun("\"museo del Carmen\" horarios", CancellationToken.None, "example.test", DateRange.Week);

        asked.ShouldBe(
        [
            new WebSearchQuery("\"museo del Carmen\" horarios", 10, "example.test", DateRange.Week),
            new WebSearchQuery("museo del Carmen horarios", 10, "example.test", DateRange.Week)
        ]);
        result["status"]!.GetValue<string>().ShouldBe("success");
        result["query"]!.GetValue<string>().ShouldBe("museo del Carmen horarios");
        result["withoutQuotes"]!.GetValue<string>().ShouldContain("exactly");
        result["results"]!.AsArray().Count.ShouldBe(1);
    }

    [Fact]
    public async Task RunAsync_WhenTheQuotedWordsMatch_SearchesOnce()
    {
        StubResults(new WebSearchResultItem("Horarios", "https://example.test/h", ["Abre a las diez"], "example.test", null));

        var result = await _tool.TestRun("\"museo del Carmen\"", CancellationToken.None);

        result["withoutQuotes"].ShouldBeNull();
        _client.Verify(c => c.SearchAsync(It.IsAny<WebSearchQuery>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData("museo horarios", 1)]
    [InlineData("\"museo\" horarios", 2)]
    [InlineData("\"\"", 1)]
    public async Task RunAsync_WhenNothingIsFoundEitherWay_SaysThereAreNoResults(string query, int searches)
    {
        StubResults();

        var result = await _tool.TestRun(query, CancellationToken.None);

        result["status"]!.GetValue<string>().ShouldBe("no_results");
        result["query"]!.GetValue<string>().ShouldBe(query);
        _client.Verify(c => c.SearchAsync(
            It.IsAny<WebSearchQuery>(), It.IsAny<CancellationToken>()), Times.Exactly(searches));
    }

    private class TestableWebSearchTool(IWebSearchClient client) : WebSearchTool
    {
        public Task<System.Text.Json.Nodes.JsonNode> TestRun(
            string query, CancellationToken ct, string? site = null, DateRange? dateRange = null)
            => RunAsync(client, query, 10, site, dateRange, ct);
    }
}