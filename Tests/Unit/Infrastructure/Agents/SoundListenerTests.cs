using Infrastructure.Agents;
using Microsoft.Extensions.AI;
using Moq;
using Shouldly;

namespace Tests.Unit.Infrastructure.Agents;

public sealed class SoundListenerTests
{
    private readonly Mock<IChatClient> _client = new();
    private IReadOnlyList<ChatMessage> _asked = [];
    private ChatOptions? _options;

    [Fact]
    public async Task TheRecording_IsAskedAboutAlone_AndTheAnswerIsWhatWasHeard()
    {
        Answers("[0] Speaker 1: Hello.\n[4.5] two beeps");

        (await Listener().WriteDownAsync([1, 2], 0, null, default)).ShouldBe("[0] Speaker 1: Hello.\n[4.5] two beeps");

        var parts = _asked.ShouldHaveSingleItem().Contents;
        var ask = parts[0].ShouldBeOfType<TextContent>().Text;
        ask.ShouldContain("Write down what is heard");
        ask.ShouldEndWith("Never guess.");
        var sound = parts[1].ShouldBeOfType<DataContent>();
        (sound.MediaType, sound.Data.ToArray()).ShouldSatisfyAllConditions(
            x => x.MediaType.ShouldBe("audio/mpeg"), x => x.Item2.ShouldBe([1, 2]));
        _options!.MaxOutputTokens.ShouldBe(500);
        _client.Verify(c => c.Dispose());
    }

    // Never in place of the account: a model asked only what somebody expects to hear would hear it.
    [Fact]
    public async Task AQuestion_IsAskedAfterTheAccount_AndOnlyTheAccountsTimesAreTheFiles()
    {
        Answers("[1] a bang\n\nIt starts at 1 s and has no pitch.");

        (await Listener().WriteDownAsync([1], 600, "Is there a pitch?", default))
            .ShouldBe("[601] a bang\n\nIt starts at 1 s and has no pitch.");

        var ask = _asked.ShouldHaveSingleItem().Contents[0].ShouldBeOfType<TextContent>().Text;
        ask.ShouldStartWith("Write down what is heard");
        ask.ShouldContain("something that is not there");
        ask.ShouldEndWith("\nIs there a pitch?");
    }

    // The model hears the stretch alone, from its own nought: the seconds are the file's once it is answered.
    // It writes minutes now and then, and a span.
    [Theory]
    [InlineData("[0] a\n[12.5] b", "[600.2] a\n[612.7] b")]
    [InlineData("[1:05] a", "[665.2] a")]
    [InlineData("[3.0 - 4.5] a", "[603.2 - 604.7] a")]
    [InlineData("[00:01:05] a", "[665.2] a")]
    [InlineData("[12.5s - 14s] a", "[612.7s - 614.2s] a")]
    [InlineData("- [12.5] a\n**[13]** b\n1. [14] c", "- [612.7] a\n**[613.2]** b\n1. [614.2] c")]
    [InlineData("[~12] a", "[~612.2] a")]
    [InlineData("[laughs] a", "[laughs] a")]
    [InlineData("nothing audible", "nothing audible")]
    [InlineData("[2] he says [3] twice", "[602.2] he says [3] twice")]
    public async Task EachLinesTime_IsTheFiles(string answered, string expected)
    {
        Answers(answered);

        (await Listener().WriteDownAsync([1], 600.2, null, default)).ShouldBe(expected);
    }

    [Fact]
    public async Task AnAnswerCutShort_SaysSo()
    {
        Answers("[0] a", ChatFinishReason.Length);

        (await Listener().WriteDownAsync([1], 0, null, default))!.ShouldContain("cut short");
    }

    [Fact]
    public async Task AFailureOrAnEmptyAnswer_IsNothingWrittenDown()
    {
        Answers(" ");
        (await Listener().WriteDownAsync([1], 0, null, default)).ShouldBeNull();

        _client.Setup(c => c.GetResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("no"));
        (await Listener().WriteDownAsync([1], 0, null, default)).ShouldBeNull();
    }

    // A read waits for it only so long, and a turn that is stopped stops it.
    [Fact]
    public async Task OnePastItsTime_IsNothingWrittenDown_AndAStoppedTurnStopsIt()
    {
        _client.Setup(c => c.GetResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions?>(), It.IsAny<CancellationToken>()))
            .Returns(async (IEnumerable<ChatMessage> _, ChatOptions? _, CancellationToken ct) =>
            {
                await Task.Delay(Timeout.Infinite, ct);
                return new ChatResponse();
            });

        (await Listener(seconds: 0.05).WriteDownAsync([1], 0, null, default)).ShouldBeNull();
        await Should.ThrowAsync<OperationCanceledException>(
            () => Listener().WriteDownAsync([1], 0, null, new CancellationToken(canceled: true)));
    }

    private SoundListener Listener(double seconds = 60) =>
        new(new SoundListeningSettings { Model = "hears", MaxOutputTokens = 500, TimeoutSeconds = seconds }, () => _client.Object);

    private void Answers(string text, ChatFinishReason? finish = null) =>
        _client.Setup(c => c.GetResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions?>(), It.IsAny<CancellationToken>()))
            .Callback((IEnumerable<ChatMessage> messages, ChatOptions? options, CancellationToken _) =>
                (_asked, _options) = ([.. messages], options))
            .ReturnsAsync(new ChatResponse(new ChatMessage(ChatRole.Assistant, text)) { FinishReason = finish ?? ChatFinishReason.Stop });
}