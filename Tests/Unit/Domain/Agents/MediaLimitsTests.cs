using System.Buffers.Binary;
using System.Text.Json;
using Domain.Agents;
using Domain.Contracts;
using Domain.DTOs.Channel;
using Domain.DTOs.FileSystem;
using Domain.Exceptions;
using Domain.Extensions;
using Infrastructure.Agents.Mcp;
using Microsoft.Extensions.AI;
using Moq;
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

    // The vendor is the model id's own prefix, a leading ~ and its letters' case aside.
    [Theory]
    [InlineData("openai/gpt-6-luna", 5)]
    [InlineData("~OpenAI/gpt-6-luna", 5)]
    [InlineData("z-ai/glm-5.3-flash", 1)]
    [InlineData("openai-like/model", 1)]
    public async Task AVendorsOwnLimits_ReachItsModelsAlone(string model, int shown)
    {
        var limits = new MediaLimits { Pictures = 2, ByVendor = Vendor("openai", new MediaLimits { Pictures = 10 }) };
        List<ChatMessage> messages = [new(ChatRole.User, "look")];
        messages.AddRange(Enumerable.Range(0, 5).SelectMany(round => Round($"call-{round}")));

        Shown(await SentAsync(messages, limits, model)).ShouldBe(shown);
    }

    // A turn can run on another model than the last one did, so bytes go only once no model has room.
    [Fact]
    public async Task APictureOutOfViewForOneModel_IsShownToTheNextWithRoomForIt()
    {
        var limits = new MediaLimits { Pictures = 2, ByVendor = Vendor("openai", new MediaLimits { Pictures = 10 }) };
        List<ChatMessage> messages = [new(ChatRole.User, "look")];
        messages.AddRange(Enumerable.Range(0, 5).SelectMany(round => Round($"call-{round}")));

        Shown(await SentAsync(messages, limits, "z-ai/glm-5.3-flash")).ShouldBe(1);
        Shown(await SentAsync(messages, limits, "openai/gpt-6-luna")).ShouldBe(5);

        messages.AddRange(Enumerable.Range(5, 6).SelectMany(round => Round($"call-{round}")));
        await SentAsync(messages, limits, "openai/gpt-6-luna");
        _store.Held.ShouldBe(Enumerable.Range(6, 5).Select(round => $"call-{round}"), ignoreOrder: true);
    }

    // Claude refuses a whole request over one picture past its size, on every turn it is still in view.
    [Fact]
    public async Task APictureLargerThanTheModelTakes_IsNamed_AndTakesNoOtherOutOfView()
    {
        var limits = new MediaLimits { PictureBytes = 2 * PictureBytes, OnePictureBytes = PictureBytes };
        List<ChatMessage> messages =
            [new(ChatRole.User, "look"), .. Round("small-1"), .. Round("small-2"), .. Sized("large", PictureBytes + 1)];

        var sent = await SentAsync(messages, limits);

        Shown(sent).ShouldBe(2);
        sent[^1].ShouldContain("/sandbox/large.png was not shown");
        sent[^1].ShouldContain("smaller copy");
        _store.Held.ShouldContain("large");
    }

    [Fact]
    public async Task APersonsPictureLargerThanTheModelTakes_IsNamed_AndNeverFetched()
    {
        var message = Photo();
        var source = new Mock<IAttachmentSource>(MockBehavior.Strict);

        var sent = await AttachmentHydration.ApplyAsync(
            [message], source.Object, null, ReadImageContext.None, new MediaLimits { OnePictureBytes = 99 }, CancellationToken.None);

        sent[0].Contents.OfType<DataContent>().ShouldBeEmpty();
        sent[0].Text.ShouldContain("photo.jpg");
        sent[0].Text.ShouldContain("too large");
    }

    // Claude takes a picture of any size up to 8000 pixels, but none over 3000 in a request of more than
    // 20. Once a conversation has passed that, a larger one is not shown again: were it back after the
    // oldest leave view, the prompt would change twice more.
    [Fact]
    public async Task APictureTooWideAmongMany_IsShownUntilThereAreMany_AndNotAfter()
    {
        var limits = new MediaLimits { Pictures = 4, ManyPictures = 3, EdgeAmongMany = 3000 };
        _store.Put("wide", PngHeader(3100));
        _store.Put("narrow", PngHeader(3000));
        List<ChatMessage> messages = [new(ChatRole.User, "look")];
        messages.AddRange(Asked("wide"));
        messages.AddRange(Asked("narrow"));
        messages.AddRange(Round("call-1"));

        (await SentAsync(messages, limits))[2].ShouldContain("picture:wide");

        messages.AddRange(Round("call-2"));
        var sent = await SentAsync(messages, limits);
        sent[2].ShouldNotContain("picture:");
        sent[2].ShouldContain("3100 pixels");
        sent[4].ShouldContain("picture:narrow");

        _store.Put("wide-again", PngHeader(3100));
        messages.AddRange(Asked("wide-again"));
        (await SentAsync(messages, limits))[^1].ShouldContain("3100 pixels");
    }

    [Fact]
    public async Task APersonsPictureTooWideAmongMany_IsNamedWithItsSize()
    {
        var source = new Mock<IAttachmentSource>();
        source.Setup(s => s.FetchAsync(
                It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string>(), It.IsAny<ConversationContext?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(PngHeader(4032));

        var sent = await AttachmentHydration.ApplyAsync(
            [Photo(), Photo()], source.Object, null, ReadImageContext.None,
            new MediaLimits { ManyPictures = 1, EdgeAmongMany = 3000 }, CancellationToken.None);

        sent.SelectMany(message => message.Contents).OfType<DataContent>().ShouldBeEmpty();
        sent[0].Text.ShouldContain("4032 pixels");
    }

    private static byte[] PngHeader(int width)
    {
        var header = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAADBwAAABACAIAAACMORI=");
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(16), width);
        return header;
    }

    // An answer held to a schema has nowhere to say its picture never arrived.
    [Fact]
    public async Task AnAnswerHeldToASchema_IsRefusedOverAPictureTooLargeForTheModel()
    {
        var message = Photo();
        message.SetResponseFormat(new ResponseFormat
        {
            Name = "meal", Schema = JsonDocument.Parse("{}").RootElement
        });

        var refusal = await Should.ThrowAsync<AttachmentRefusedException>(() => AttachmentHydration.ApplyAsync(
            [message], Mock.Of<IAttachmentSource>(), null, ReadImageContext.None, new MediaLimits { OnePictureBytes = 99 },
            CancellationToken.None));

        refusal.Message.ShouldContain("photo.jpg");
    }

    private static ChatMessage Photo()
    {
        var message = new ChatMessage(ChatRole.User, "what is this?");
        message.SetAttachments([new AttachmentReference
        {
            Id = "a/1", FileName = "photo.jpg", MediaType = "image/jpeg", SizeBytes = 100
        }]);
        message.SetAttachmentChannelId("signalr");
        return message;
    }

    private const int PictureBytes = 4;
    private const int ClipBytes = 10;

    private static Dictionary<string, MediaLimits> Vendor(string name, MediaLimits limits) => new() { [name] = limits };

    private IEnumerable<ChatMessage> Sized(string call, long bytes) =>
        Answered([call], _ => FsResultContract.ToNode(new FsImageReadResult
        {
            FilePath = $"/sandbox/{call}.png", MediaType = "image/png", SizeBytes = bytes, Shown = true
        }));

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
            _store.Put(call, [1, 2, 3, 4]);
        }

        return Asked(calls, envelope);
    }

    private static IEnumerable<ChatMessage> Asked(string call) =>
        Asked([call], _ => FsResultContract.ToNode(new FsImageReadResult
        {
            FilePath = $"/sandbox/{call}.png", MediaType = "image/png", SizeBytes = PictureBytes, Shown = true
        }));

    private static IEnumerable<ChatMessage> Asked(string[] calls, Func<string, object?> envelope) =>
        [
            new ChatMessage(ChatRole.Assistant, [.. calls.Select(call => new FunctionCallContent(call, "file_read"))]),
            new ChatMessage(ChatRole.Tool, [.. calls.Select(call => new FunctionResultContent(call, envelope(call)))])
        ];

    // Each message as the wire would read it: a picture by the call it answers, anything else by its words.
    private async Task<IReadOnlyList<string>> SentAsync(
        IReadOnlyList<ChatMessage> messages, MediaLimits limits, string model = "test/model")
    {
        var sent = await AttachmentHydration.ApplyAsync(
            messages, null, null, new ReadImageContext(_store, Conversation), limits, CancellationToken.None,
            ModelInputs.Everything(model));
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
        private readonly Dictionary<string, byte[]> _held = [];

        public IEnumerable<string> Held => _held.Keys;

        public void Put(string callId, byte[] bytes) => _held[callId] = bytes;

        public Task PutAsync(string conversationId, string callId, ReadImage image, CancellationToken ct)
        {
            _held[callId] = image.Bytes;
            return Task.CompletedTask;
        }

        public Task<ReadImage?> GetAsync(string conversationId, string callId, CancellationToken ct) =>
            Task.FromResult(_held.TryGetValue(callId, out var bytes)
                ? new ReadImage { VirtualPath = callId, MediaType = "image/png", Bytes = bytes }
                : null);

        public Task DeleteAsync(string conversationId, string callId, CancellationToken ct)
        {
            _held.Remove(callId);
            return Task.CompletedTask;
        }
    }
}