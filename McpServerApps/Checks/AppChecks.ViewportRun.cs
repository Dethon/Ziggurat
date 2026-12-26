using System.Collections.Concurrent;
using Domain.Apps;

namespace McpServerApps.Checks;

public sealed partial class AppChecks
{
    private sealed class ViewportRun(CheckViewport viewport, CheckRecord.Viewport did)
    {
        public CheckViewport Viewport => viewport;
        public ConcurrentQueue<ConsoleEntry> Console { get; } = new();
        public ConcurrentQueue<FailedRequest> Failed { get; } = new();
        public ConcurrentQueue<PolicyViolation> Violations { get; } = new();
        public ConcurrentQueue<Task<RefusedRead>> Refusals { get; } = new();
        public ConcurrentQueue<Task<FailedAsk?>> FailedAsks { get; } = new();
        // The writes' answers.
        public ConcurrentQueue<Task> Answers { get; } = new();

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

        // Addresses answered with the tools' envelope.
        public ConcurrentQueue<string> EnvelopeUrls { get; } = new();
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

        // Chromium logs every answer of 400 or worse as an error at the address asked ("<url>:0:0"); for an
        // envelope answer that line says nothing the entry does not.
        private bool IsRefusalsOwn(ConsoleEntry entry) =>
            entry is { Type: "error", Location: { } at }
            && EnvelopeUrls.Any(url => at.StartsWith(url + ":", StringComparison.Ordinal));

        public ViewportReport Report() =>
            Apart.Length == 0 ? Own() : Together(Own(), [.. Apart.Select(page => page?.Own())]);

        private ViewportReport Own() =>
            new()
            {
                Name = viewport.Name,
                Width = viewport.Width,
                Height = viewport.Height,
                Screenshot = Screenshot,
                ScreenshotAfter = ScreenshotAfter,
                Settled = Settled,
                Finished = Finished,
                Error = Error,
                Console = [.. Console.Where(entry => !IsRefusalsOwn(entry)).Take(MaxEntries)],
                FailedRequests = [.. Failed.Take(MaxEntries)],
                PolicyViolations = [.. Violations.Take(MaxEntries)],
                RefusedReads = [.. Refusals.Where(refusal => refusal.IsCompletedSuccessfully).Select(refusal => refusal.Result).Take(MaxEntries)],
                FailedAsks =
                [
                    .. FailedAsks.Where(ask => ask.IsCompletedSuccessfully).Select(ask => ask.Result).OfType<FailedAsk>().Take(MaxEntries)
                ],
                Writes = did.Listed<AppWriteEntry>(MaxEntries),
                AskWrites = did.Listed<CheckAskWrites>(MaxEntries),
                Notifications = did.Listed<AppNotificationEntry>(MaxEntries),
                Accessibility = Accessibility,
                Assertions = [.. Assertions],
                Running = Running is { } cut ? [cut] : []
            };
    }
}