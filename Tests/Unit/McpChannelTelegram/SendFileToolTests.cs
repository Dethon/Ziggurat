using Domain.DTOs.Household;
using McpChannelTelegram.McpTools;
using McpChannelTelegram.Services;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Shouldly;
using Telegram.Bot;
using Telegram.Bot.Requests;
using Telegram.Bot.Types;

namespace Tests.Unit.McpChannelTelegram;

// A file the turn shows its person arrives in their chat as the file it is: a picture as a photo, anything
// else as a document under its own name, in the thread the conversation is.
public class SendFileToolTests
{
    private readonly Mock<ITelegramBotClient> _botClient = new();
    private readonly IServiceProvider _services;
    private readonly string _content = Convert.ToBase64String([1, 2, 3]);

    public SendFileToolTests()
    {
        var botRegistry = new BotRegistry(null, _ => _botClient.Object);
        botRegistry.Replace([new HouseholdTelegramBot("household-home", "jack", "1001:jack")]);
        botRegistry.RegisterChat(100, botRegistry.All.Single());
        _services = new ServiceCollection().AddSingleton(botRegistry).BuildServiceProvider();
    }

    [Fact]
    public async Task ADocument_IsSentAsADocument_UnderItsOwnName_InTheConversationsThread()
    {
        SendDocumentRequest? sent = null;
        _botClient.Setup(b => b.SendRequest(It.IsAny<SendDocumentRequest>(), It.IsAny<CancellationToken>()))
            .Callback((Telegram.Bot.Requests.Abstractions.IRequest<Message> r, CancellationToken _) => sent = (SendDocumentRequest)r)
            .ReturnsAsync(new Message());

        var result = await SendFileTool.McpRun("100:7", "report.pdf", "application/pdf", _content, _services);

        result.ShouldBe("ok");
        sent.ShouldNotBeNull();
        (sent!.ChatId!.Identifier, sent.MessageThreadId).ShouldBe((100, 7));
        var file = sent.Document.ShouldBeOfType<InputFileStream>();
        file.FileName.ShouldBe("report.pdf");
        Bytes(file).ShouldBe([1, 2, 3]);
        _botClient.Verify(b => b.SendRequest(It.IsAny<SendPhotoRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData("image/png")]
    [InlineData("image/jpeg")]
    [InlineData("image/webp")]
    public async Task APicture_IsSentAsAPhoto(string mediaType)
    {
        _botClient.Setup(b => b.SendRequest(It.IsAny<SendPhotoRequest>(), It.IsAny<CancellationToken>())).ReturnsAsync(new Message());

        (await SendFileTool.McpRun("100:7", "cat.png", mediaType, _content, _services)).ShouldBe("ok");

        _botClient.Verify(b => b.SendRequest(
            It.Is<SendPhotoRequest>(r => r.ChatId!.Identifier == 100 && r.MessageThreadId == 7), It.IsAny<CancellationToken>()), Times.Once);
        _botClient.Verify(b => b.SendRequest(It.IsAny<SendDocumentRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // Telegram shrinks a photo and refuses one it cannot read as a picture: what it will not take as a
    // photo still arrives, whole, as the file.
    [Theory]
    [InlineData("image/svg+xml")]
    [InlineData("image/gif")]
    public async Task APictureTelegramShowsNoPhotoOf_IsSentAsADocument(string mediaType)
    {
        _botClient.Setup(b => b.SendRequest(It.IsAny<SendDocumentRequest>(), It.IsAny<CancellationToken>())).ReturnsAsync(new Message());

        (await SendFileTool.McpRun("100:7", "drawing", mediaType, _content, _services)).ShouldBe("ok");

        _botClient.Verify(b => b.SendRequest(It.IsAny<SendDocumentRequest>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task APhotoTelegramRefuses_IsSentAgainAsADocument()
    {
        _botClient.Setup(b => b.SendRequest(It.IsAny<SendPhotoRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new Telegram.Bot.Exceptions.ApiRequestException("Bad Request: PHOTO_INVALID_DIMENSIONS", 400));
        _botClient.Setup(b => b.SendRequest(It.IsAny<SendDocumentRequest>(), It.IsAny<CancellationToken>())).ReturnsAsync(new Message());

        (await SendFileTool.McpRun("100:7", "wide.png", "image/png", _content, _services)).ShouldBe("ok");

        _botClient.Verify(b => b.SendRequest(It.IsAny<SendDocumentRequest>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task AChatNoBotWritesThrough_IsRefused_NamingIt()
    {
        var refusal = await Should.ThrowAsync<InvalidOperationException>(
            () => SendFileTool.McpRun("555:1", "a.txt", "text/plain", _content, _services));

        refusal.Message.ShouldContain("555");
    }

    private static byte[] Bytes(InputFileStream file)
    {
        using var held = new MemoryStream();
        file.Content.Position = 0;
        file.Content.CopyTo(held);
        return held.ToArray();
    }
}