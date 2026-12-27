using Domain.DTOs.Channel;

namespace McpChannelSignalR.Services;

public interface IStreamService
{
    // False where nothing streams for it to go to: nobody has the topic open, or its reply was stopped here.
    Task<bool> WriteReplyAsync(SendReplyParams p);

    // What send_reply answers a written reply with (ReplyReceipt).
    ReplyReceipt ReceiptFor(SendReplyParams p);
}