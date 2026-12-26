using WebChat.Client.Models;

namespace WebChat.Client.Components;

public static class ChatInputLogic
{
    // A message with attachments and no text at all is a normal thing to send: nobody should be
    // made to type something meaningless before a photo. A file still uploading holds the send,
    // because it has no reference to travel with yet. A reply running holds nothing: a message sent
    // then waits in the topic's queue for its turn.
    public static bool CanSend(
        bool disabled,
        string? inputText,
        int readyAttachments = 0,
        bool uploadInFlight = false) =>
        !disabled
        && !uploadInFlight
        && (!string.IsNullOrWhiteSpace(inputText) || readyAttachments > 0);

    // Enter sends only where there is another way to a new line. A phone's keyboard has no Shift to
    // hold, so there Enter is the new line and Send is the button under the thumb.
    public static bool SendsOnEnter(string key, bool shift, Func<bool> enterAddsALine) =>
        key == "Enter" && !shift && !enterAddsALine();

    // What the composer says in a topic the viewer may read and not write in — another person's
    // private one, seen by whoever sees all conversations — rather than taking a message the hub
    // refuses, which showed as sent and then as the server unreachable.
    public static string? ReadOnlyNote(StoredTopic? topic, string? viewerId) =>
        topic is null || topic.MayContinue(viewerId)
            ? null
            : $"{topic.OwnerName ?? "Someone else"}'s conversation is private: you can read it, and only they can write in it.";
}