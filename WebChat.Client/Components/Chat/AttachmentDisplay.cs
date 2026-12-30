using Domain.DTOs.Channel;

namespace WebChat.Client.Components.Chat;

public enum AttachmentShape
{
    Thumbnail,
    Clip,
    Sound,
    Visual,
    Chip
}

public sealed record ShownAttachment(AttachmentReference Reference, AttachmentShape Shape);

// What a message's attachments look like in the transcript. A clip plays where it sits and its
// stills are left out: a review copy shows what a video model was sent, and WebChat is never handed
// the stills (ADR 0046). Pictures no clip names are photos and show as they always did.
public static class AttachmentDisplay
{
    public static IReadOnlyList<ShownAttachment> For(IReadOnlyList<AttachmentReference>? attachments) =>
        attachments is null
            ? []
            : ClipStills.Without(attachments).Select(a => new ShownAttachment(a, ShapeOf(a))).ToList();

    // A thumbnail and a clip need a minted URL to render at all; a chip asks for one when clicked, and a
    // visual for its own as it is drawn (VisualFrame).
    public static IReadOnlyList<string> Previewed(IEnumerable<ShownAttachment> shown) =>
        shown.Where(s => s.Shape is not (AttachmentShape.Chip or AttachmentShape.Visual)).Select(s => s.Reference.Id).ToList();

    // A recording is no attachment kind (no model is sent one as bytes), but it plays where it sits.
    private static AttachmentShape ShapeOf(AttachmentReference file) => AttachmentKinds.ForMediaType(file.MediaType) switch
    {
        AttachmentKind.Image => AttachmentShape.Thumbnail,
        AttachmentKind.Video => AttachmentShape.Clip,
        _ when AttachmentKinds.IsRecording(file.MediaType) => AttachmentShape.Sound,
        _ when file is { Visual: true, MediaType: "text/html" } => AttachmentShape.Visual,
        _ => AttachmentShape.Chip
    };
}