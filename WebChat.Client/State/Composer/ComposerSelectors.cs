using Domain.DTOs.Channel;
using WebChat.Client.State.AgentSettings;

namespace WebChat.Client.State.Composer;

// What the composer holds, answered for the two callers that ask: the send, which needs the files
// that will travel, and the input, which needs to know whether it may go at all. No model refuses a
// file here: the agent puts what its model cannot read in the sandbox and names it to the model.
public static class ComposerSelectors
{
    // Everything that has been accepted, whether or not it has finished uploading: a file still
    // going up counts against the per-message maximum, and one already refused does not.
    public static IEnumerable<ComposerAttachment> Sendable(IReadOnlyList<ComposerAttachment> attachments) =>
        attachments.Where(a => a.Status != AttachmentStatus.Failed);

    // Only the files that finished. One still uploading has no reference to send yet, and a
    // refused one never will; both stay in the composer rather than silently going along.
    public static IReadOnlyList<ComposerAttachment> Ready(IReadOnlyList<ComposerAttachment> attachments) =>
        attachments.Where(a => a is { Status: AttachmentStatus.Ready, Reference: not null }).ToList();

    public static IReadOnlyList<AttachmentReference>? References(
        IReadOnlyList<ComposerAttachment> attachments) =>
        attachments.Count == 0 ? null : attachments.Select(a => a.Reference!).ToList();

    public static bool HasUploadInFlight(IReadOnlyList<ComposerAttachment> attachments) =>
        attachments.Any(a => a.Status == AttachmentStatus.Uploading);

    // The controls on the right: the one the person is about to use, and Stop beside it while the
    // reply runs. Stop no longer takes Send's place — a message sent mid-reply is queued — so
    // sending and stopping never compete for one button.
    public static ComposerControls Controls(
        bool isStreaming, string? text, int readyAttachments, DictationStatus dictation, bool speech) =>
        new(SendControl(text, readyAttachments, dictation, speech), Stop: isStreaming);

    // The microphone only where Send would have nothing to send, so the control under the thumb is
    // never dead. An open microphone holds the spot even against text — the strip is what is on
    // screen, and the control must not change under the finger holding it. A household with no
    // speech (ComposerState.Speech) has no microphone to offer: its control is always Send.
    public static SendControl SendControl(
        string? text, int readyAttachments, DictationStatus dictation, bool speech) => true switch
        {
            _ when dictation is DictationStatus.Recording or DictationStatus.Latched =>
                Composer.SendControl.Microphone,
            _ when !speech => Composer.SendControl.Send,
            _ when !string.IsNullOrWhiteSpace(text) || readyAttachments > 0 => Composer.SendControl.Send,
            _ => Composer.SendControl.Microphone
        };

    // Voice mode is for talking instead of typing: with something to send the row is Send's, and an
    // open dictation holds the microphone it would take. Once on, the button is how it is ended.
    // Nor is it offered to a household with no speech, which could neither be heard nor answered.
    public static bool OffersVoiceMode(
        string? text, int readyAttachments, DictationStatus dictation, bool voiceOn, bool speech) =>
        voiceOn
        || (dictation is not (DictationStatus.Recording or DictationStatus.Latched)
            && SendControl(text, readyAttachments, dictation, speech) == Composer.SendControl.Microphone);

    // Words are added to what was typed rather than replacing it: dictating must never destroy
    // half a sentence somebody had already thumbed in.
    public static string Append(string? existing, string transcript) =>
        string.IsNullOrWhiteSpace(existing) ? transcript : $"{existing.TrimEnd()} {transcript}";

    // A paragraph break, so each message given back stays a paragraph of its own beside the next and
    // what is typed.
    public const string ReturnedSeparator = "\n\n";

    // Handed words put where they belong in what is typed, which is never lost: a fork's words follow
    // it, a message given back from the queue goes before it, since it was written first.
    public static string Place(string? existing, HandedWords words) => words.Placement switch
    {
        TextPlacement.Before when !string.IsNullOrWhiteSpace(existing) => $"{words.Text}{ReturnedSeparator}{existing}",
        TextPlacement.Below when !string.IsNullOrWhiteSpace(existing) => $"{existing.TrimEnd()}{ReturnedSeparator}{words.Text}",
        TextPlacement.Before or TextPlacement.Below => words.Text,
        _ => Append(existing, words.Text)
    };
}