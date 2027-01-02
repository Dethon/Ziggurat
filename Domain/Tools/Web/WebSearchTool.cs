using System.Text.Json.Nodes;
using Domain.Contracts;

namespace Domain.Tools.Web;

public class WebSearchTool
{
    public const string Name = "web_search";

    // What the tool does and what comes back. When an excerpt is answered from and when its page is
    // opened is the result's note and the web-browsing skill's, loaded before any web call by rule,
    // and not re-sent per request.
    protected const string Description = """
                                         Searches the web. Each result carries title, URL, domain, excerpts of the page as
                                         it was last crawled, and the publication date when known.
                                         """;

    protected async Task<JsonNode> RunAsync(
        IWebSearchClient searchClient,
        string query,
        int maxResults,
        string? site,
        DateRange? dateRange,
        CancellationToken ct)
    {
        // Some models open a turn with a search for the literal word "noop" and then do the real
        // work — a throat-clearing probe, not an information need. Answering it here keeps the
        // billed search API and its latency out of a turn that never wanted the web; the eval's
        // checks ignore the same query by the same definition.
        if (string.Equals(query.Trim(), "noop", StringComparison.OrdinalIgnoreCase))
        {
            return new JsonObject
            {
                ["status"] = "noop",
                ["query"] = query,
                ["totalResults"] = 0,
                ["results"] = new JsonArray(),
                ["message"] = "No search was performed: 'noop' asks for nothing. Call web_search "
                              + "only with a real information need; continue with the user's request."
            };
        }

        var searchQuery = new WebSearchQuery(
            Query: query,
            MaxResults: Math.Clamp(maxResults, 1, 20),
            Site: site,
            DateRange: dateRange
        );

        var result = await searchClient.SearchAsync(searchQuery, ct);
        var withoutQuotes = result.Results.Count == 0
            ? await SearchWithoutQuotesAsync(searchClient, searchQuery, ct)
            : null;
        result = withoutQuotes ?? result;

        if (result.Results.Count == 0)
        {
            return new JsonObject
            {
                ["status"] = "no_results",
                ["query"] = result.Query,
                ["totalResults"] = 0,
                ["results"] = new JsonArray(),
                ["suggestion"] = "No results found. Try broader search terms or check spelling."
            };
        }

        var resultsArray = new JsonArray();
        foreach (var item in result.Results)
        {
            resultsArray.Add(new JsonObject
            {
                ["title"] = item.Title,
                ["url"] = item.Url,
                ["excerpts"] = new JsonArray([.. item.Excerpts.Select(excerpt => JsonValue.Create(excerpt))]),
                ["domain"] = item.Domain,
                ["datePublished"] = item.DatePublished?.ToString("yyyy-MM-dd")
            });
        }

        var answer = new JsonObject
        {
            ["status"] = "success",
            // Where the model reads it: at the moment the excerpts are in front of it. The same
            // rule was tried as prompt prose and measurably changed nothing.
            ["note"] = "Excerpts are the page's own words as it was last crawled. When one states the "
                       + "fact asked for, answer from it. Open the page with web_browse when none does, "
                       + "when they disagree, when the fact changes (a price, opening hours, the weather, "
                       + "the latest of anything) or when a wrong answer would do harm (a dose, a deadline).",
            ["query"] = result.Query,
            ["totalResults"] = result.TotalResults,
            ["results"] = resultsArray,
            ["searchEngine"] = result.SearchEngine,
            ["searchTime"] = result.SearchTimeSeconds
        };

        if (withoutQuotes is not null)
        {
            answer["withoutQuotes"] = "Nothing matches the quoted words exactly; these results are for "
                                      + "the same words without the quotes.";
        }

        return answer;
    }

    // Quotes ask for the exact words, and a phrase no page spells that way finds nothing: a third of
    // production's quoted searches, against none of the plain ones. Null when there were no quotes to
    // drop or the words find nothing without them either.
    private static async Task<WebSearchResult?> SearchWithoutQuotesAsync(
        IWebSearchClient searchClient, WebSearchQuery query, CancellationToken ct)
    {
        var words = query.Query.Replace("\"", "").Trim();
        if (words.Length == 0 || words == query.Query.Trim())
        {
            return null;
        }

        var result = await searchClient.SearchAsync(query with { Query = words }, ct);
        return result.Results.Count == 0 ? null : result;
    }
}