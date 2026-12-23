using Domain.Agents;
using Domain.Contracts;
using Domain.DTOs.FileSystem;
using Infrastructure.Agents.Mcp;
using Microsoft.Extensions.AI;
using Shouldly;

namespace Tests.Unit.Domain.Agents;

// What a picture leaving view costs: the prompt is changed where it sat, and everything after it is
// billed again as new. A conversation at its limits that dropped one picture for each it read missed the
// cache on 55 of the 62 requests that followed a read (prod, 2026-12-23), so the oldest go together, down
// to half, and the requests until the limit is met again begin as the one before them did.
public class MediaLimitsTests
{
    private const string Conversation = "conv-1";

    private readonly FakeStore _store = new();

    [Fact]
    public async Task PicturesReadPastTheLimit_ChangeWhatWasAlreadySentOnceForHalfTheLimit()
    {
        var limits = new MediaLimits { Pictures = 10 };
        List<ChatMessage> messages = [new(ChatRole.User, "make it look like this")];
        var sends = new List<IReadOnlyList<string>>();

        foreach (var round in Enumerable.Range(0, 40))
        {
            messages.AddRange(Round($"call-{round}"));
            sends.Add(await SentAsync(messages, limits));
        }

        sends.ShouldAllBe(sent => Shown(sent) <= 10);
        sends.ShouldAllBe(sent => sent[sent.Count - 1].Contains("picture:"));
        sends.Zip(sends.Skip(1)).Count(pair => !pair.Second.Take(pair.First.Count).SequenceEqual(pair.First)).ShouldBe(5);
    }

    [Fact]
    public async Task PictureBytesPastTheLimit_LeaveHalfOfThem()
    {
        List<ChatMessage> messages = [new(ChatRole.User, "look")];
        messages.AddRange(Enumerable.Range(0, 11).SelectMany(round => Round($"call-{round}")));

        var sent = await SentAsync(messages, new MediaLimits { PictureBytes = 10 * PictureBytes });

        Shown(sent).ShouldBe(5);
    }

    // The pictures of the round just answered are what the model asked to see now: half the limit is
    // made up of older ones, never of them.
    [Fact]
    public async Task ARoundThatPassesTheLimit_IsShownWhole()
    {
        List<ChatMessage> messages = [new(ChatRole.User, "look")];
        messages.AddRange(Enumerable.Range(0, 5).SelectMany(round => Round($"old-{round}")));
        messages.AddRange(Round([.. Enumerable.Range(0, 8).Select(call => $"new-{call}")]));

        var sent = await SentAsync(messages, new MediaLimits { Pictures = 10 });

        Shown(sent).ShouldBe(8);
        Shown([sent[^1]]).ShouldBe(8);
    }

    // Clips have a budget of their own, so passing it takes clips out of view and no picture.
    [Fact]
    public async Task ClipsPastTheirBudget_LeaveThePicturesInView()
    {
        List<ChatMessage> messages = [new(ChatRole.User, "look"), .. Round("picture-1")];
        messages.AddRange(Enumerable.Range(0, 5).SelectMany(round => Clip($"clip-{round}")));

        var sent = await SentAsync(messages, new MediaLimits { ReadClipBytes = 4 * ClipBytes });

        sent[2].ShouldContain("picture:picture-1");
        sent.Count(message => message.Contains("picture:clip-")).ShouldBe(2);
    }

    private const int PictureBytes = 4;
    private const int ClipBytes = 10;

    private IEnumerable<ChatMessage> Round(params string[] calls) =>
        Answered(calls, call => FsResultContract.ToNode(new FsImageReadResult
        {
            FilePath = $"/sandbox/{call}.png", MediaType = "image/png", SizeBytes = PictureBytes, Shown = true
        }));

    private IEnumerable<ChatMessage> Clip(string call) =>
        Answered([call], _ => FsResultContract.ToNode(new FsVideoReadResult
        {
            FilePath = $"/sandbox/{call}.mp4", MediaType = "video/mp4", SizeBytes = 900, DurationSeconds = 42,
            FromSeconds = 0, ToSeconds = 42, Shown = true, ClipBytes = ClipBytes, Stills = 0, StillBytes = 0
        }));

    private IEnumerable<ChatMessage> Answered(string[] calls, Func<string, object?> envelope)
    {
        foreach (var call in calls)
        {
            _store.Put(call);
        }

        return
        [
            new ChatMessage(ChatRole.Assistant, [.. calls.Select(call => new FunctionCallContent(call, "file_read"))]),
            new ChatMessage(ChatRole.Tool, [.. calls.Select(call => new FunctionResultContent(call, envelope(call)))])
        ];
    }

    // Each message as the wire would read it: a picture by the call it answers, anything else by its words.
    private async Task<IReadOnlyList<string>> SentAsync(IReadOnlyList<ChatMessage> messages, MediaLimits limits)
    {
        var sent = await AttachmentHydration.ApplyAsync(
            messages, null, null, new ReadImageContext(_store, Conversation), limits, CancellationToken.None);
        return [.. sent.Select(message => string.Join("|", message.Contents.Select(content => content switch
        {
            FunctionResultContent { Result: IEnumerable<AIContent> parts } result =>
                string.Join(",", parts.Select(part => part is DataContent ? $"picture:{result.CallId}" : part.ToString())),
            FunctionResultContent result => result.Result?.ToString(),
            _ => content.ToString()
        })))];
    }

    private static int Shown(IEnumerable<string> sent) =>
        sent.Sum(message => message.Split("picture:").Length - 1);

    private sealed class FakeStore : IReadImageStore
    {
        private readonly HashSet<string> _held = [];

        public void Put(string callId) => _held.Add(callId);

        public Task PutAsync(string conversationId, string callId, ReadImage image, CancellationToken ct)
        {
            _held.Add(callId);
            return Task.CompletedTask;
        }

        public Task<ReadImage?> GetAsync(string conversationId, string callId, CancellationToken ct) =>
            Task.FromResult(_held.Contains(callId)
                ? new ReadImage { VirtualPath = callId, MediaType = "image/png", Bytes = [1, 2, 3, 4] }
                : null);

        public Task DeleteAsync(string conversationId, string callId, CancellationToken ct)
        {
            _held.Remove(callId);
            return Task.CompletedTask;
        }
    }
}