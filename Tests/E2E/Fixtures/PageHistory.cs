using Microsoft.Playwright;

namespace Tests.E2E.Fixtures;

// What a page said went wrong, asked of the browser after the fact, so it needs no listener on pages made
// anywhere: its console's errors and warnings, its uncaught errors, and the requests that failed or were
// refused. Once in a loaded run five pages at once never booted ("An unhandled error has occurred") and
// nothing in their failures said why.
internal static class PageHistory
{
    public static async Task<string> DescribeAsync(IPage page)
    {
        var requests = new List<string>();
        var errors = new List<string>();
        try
        {
            foreach (var request in await page.RequestsAsync())
            {
                if (request.Failure is { } failure)
                {
                    requests.Add($"failed {request.Method} {request.Url}: {failure}");
                }
                else if (await AnsweredAsync(request) is { Status: >= 400 } response)
                {
                    requests.Add($"{response.Status} {request.Method} {request.Url}");
                }
            }

            errors.AddRange((await page.ConsoleMessagesAsync())
                .Where(m => m.Type is "error" or "warning" && !m.Text.Contains("blocked by Playwright"))
                .Select(m => $"console {m.Type}: {m.Text}"));
            errors.AddRange((await page.PageErrorsAsync()).Select(error => $"page error: {error}"));
        }
        catch (PlaywrightException ex)
        {
            errors.Add($"(the page's history could not be read: {ex.Message})");
        }

        // Capped apiece and the errors last, so a page that failed many requests still shows why.
        var lines = requests.TakeLast(20).Concat(errors.TakeLast(20)).ToList();
        return lines.Count == 0 ? "nothing failed that the page saw" : string.Join("\n", lines);
    }

    // A request still in flight is waited for by ResponseAsync, and one that never ends (a long poll) would hold
    // the description: it is read as having no answer yet.
    private static async Task<IResponse?> AnsweredAsync(IRequest request)
    {
        try
        {
            return await request.ResponseAsync().WaitAsync(TimeSpan.FromSeconds(1));
        }
        catch (TimeoutException)
        {
            return null;
        }
    }

    // Runs a wait that the page's boot is part of, and says, if it fails, what the page saw go wrong.
    public static async Task ExplainingAsync(IPage page, Func<Task> wait)
    {
        try
        {
            await wait();
        }
        catch (Exception ex) when (ex is TimeoutException or PlaywrightException)
        {
            throw new TimeoutException($"{ex.Message}\n--- what the page saw go wrong ---\n{await DescribeAsync(page)}", ex);
        }
    }
}