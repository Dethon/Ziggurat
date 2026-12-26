using System.Collections.Concurrent;
using Domain.Apps;

namespace McpServerApps.Checks;

public sealed partial class AppChecks
{
    private sealed class ViewportRun(CheckViewport viewport, CheckRecord.Viewport did, string origin)
    {
        public CheckViewport Viewport => viewport;
        public ConcurrentQueue<ConsoleEntry> Console { get; } = new();
        public ConcurrentQueue<FailedRequest> Failed { get; } = new();
        public ConcurrentQueue<PolicyViolation> Violations { get; } = new();

        private readonly ConcurrentDictionary<string, TaskCompletionSource> _sent = new(StringComparer.Ordinal);

        public void Sent(string request) =>
            _sent.TryAdd(request, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));

        public void Answered(string? request)
        {
            if (request is not null && _sent.TryRemove(request, out var sent))
            {
                sent.TrySetResult();
            }
        }

        // A new document: the old one's writes are no longer waited on; what reached the server is kept.
        public void Replaced()
        {
            foreach (var request in _sent.Keys)
            {
                Answered(request);
            }
        }

        // Every write sent is answered (the server keeps one before answering) and every one the server is still
        // answering (a worker's) kept; one sent after this is asked is not waited for.
        public async Task<ListedWrites> WritesAsync(CancellationToken stopped)
        {
            await Task.WhenAll(_sent.Values.Select(sent => sent.Task)).WaitAsync(stopped);
            await did.AnsweredAsync().WaitAsync(stopped);
            return new ListedWrites(did.Listed<AppWriteEntry>(MaxEntries), did.Listed<CheckAskWrites>(MaxEntries),
                did.Listed<AppNotificationEntry>(MaxEntries));
        }

        public List<AssertionOutcome> Assertions { get; } = [];
        public CutAssertion? Running { get; set; }

        // A parallel check's assertions, a page each, in the files' order: null where one never opened.
        public ViewportRun?[] Apart { get; set; } = [];
        public string? Screenshot { get; set; }
        public string? ScreenshotAfter { get; set; }
        public string? Accessibility { get; set; }
        public bool Settled { get; set; }
        public bool Finished { get; set; }
        public string? Error { get; set; }

        // A call the check's record lists as it was answered is no failed request beside it.
        private bool IsListed(FailedRequest failed) =>
            failed is { Method: "POST", Status: { } status } && PathOn(failed.Url, origin) is { } path && did.Lists(path, status);

        public ViewportReport Report() =>
            Apart.Length == 0 ? Own() : Together(Own(), [.. Apart.Select(page => page?.Own())]);

        private ViewportReport Own()
        {
            var failed = Failed.ToLookup(IsListed);
            // Chromium logs every answer of 400 or worse as an error at the address asked ("<url>:0:0"); for one
            // listed, that line says nothing its entry does not.
            var listed = failed[true].Select(call => $"{call.Url}:").ToHashSet();
            return new ViewportReport
            {
                Name = viewport.Name,
                Width = viewport.Width,
                Height = viewport.Height,
                Screenshot = Screenshot,
                ScreenshotAfter = ScreenshotAfter,
                Settled = Settled,
                Finished = Finished,
                Error = Error,
                Console =
                [
                    .. Console.Where(entry => entry is not { Type: "error", Location: { } at }
                                              || !listed.Any(url => at.StartsWith(url, StringComparison.Ordinal))).Take(MaxEntries)
                ],
                FailedRequests = [.. failed[false].Take(MaxEntries)],
                PolicyViolations = [.. Violations.Take(MaxEntries)],
                RefusedReads = did.Listed<RefusedRead>(MaxEntries),
                FailedAsks = did.Listed<FailedAsk>(MaxEntries),
                Writes = did.Listed<AppWriteEntry>(MaxEntries),
                AskWrites = did.Listed<CheckAskWrites>(MaxEntries),
                Notifications = did.Listed<AppNotificationEntry>(MaxEntries),
                Accessibility = Accessibility,
                Assertions = [.. Assertions],
                Running = Running is { } cut ? [cut] : []
            };
        }
    }
}