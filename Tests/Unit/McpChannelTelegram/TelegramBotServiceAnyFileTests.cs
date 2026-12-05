using Domain.DTOs.Channel;
using Shouldly;
using Telegram.Bot.Types;

namespace Tests.Unit.McpChannelTelegram;

// Any file a person attaches goes to the agent, whatever the model can read: what it cannot take as
// bytes is put in the sandbox and named to it, so nothing is refused over the model here.
public class TelegramBotServiceAnyFileTests : IDisposable
{
    private readonly TelegramPollingHarness _harness = new();

    // The channel never asks which model the turn runs on.
    [Fact]
    public async Task AnImage_IsEmittedWhateverTheModel()
    {
        var message = TelegramPollingHarness.MediaMessage(caption: "/ask what is this");
        message.Photo = TelegramPollingHarness.Photo();

        var attachment = await DriveAsync(message);

        attachment.MediaType.ShouldBe("image/jpeg");
        _harness.Sent.ShouldBeEmpty();
    }

    [Fact]
    public async Task ASpreadsheet_IsEmittedAsWhatTelegramSaidItIs()
    {
        var message = TelegramPollingHarness.MediaMessage(caption: "/ask total this");
        message.Document = TelegramPollingHarness.Document(fileName: "sheet.xlsx", mimeType: "application/vnd.ms-excel");

        var attachment = await DriveAsync(message);

        attachment.FileName.ShouldBe("sheet.xlsx");
        attachment.MediaType.ShouldBe("application/vnd.ms-excel");
        _harness.Sent.ShouldBeEmpty();
    }

    // A reference always names a type; a file Telegram typed nothing for, under a name that says
    // nothing either, is some bytes.
    [Fact]
    public async Task AFileOfNoTypeTelegramOrItsNameKnows_IsEmittedAsBytes()
    {
        var message = TelegramPollingHarness.MediaMessage(caption: "/ask open this");
        message.Document = TelegramPollingHarness.Document(fileName: "dump.weird", mimeType: null);

        var attachment = await DriveAsync(message);

        attachment.MediaType.ShouldBe("application/octet-stream");
    }

    public void Dispose() => _harness.Dispose();

    private async Task<AttachmentReference> DriveAsync(Message message)
    {
        await _harness.ReceiveAsync();
        _harness.Enqueue(new Update { Id = 1, Message = message });
        await _harness.RunAsync();

        return (await _harness.ReceiveAsync()).ShouldHaveSingleItem().Message!.Attachments.ShouldNotBeNull().ShouldHaveSingleItem();
    }
}