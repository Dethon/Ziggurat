using JetBrains.Annotations;

namespace Domain.DTOs.Channel;

// A clip's stills are pictures of the same message that stand in for the clip where it cannot be
// watched (ADR 0045). Wherever the clip itself goes — to a model that takes video, into a review
// copy, onto the transcript — they are left behind, so this is the one reading of which they are.
[PublicAPI]
public static class ClipStills
{
    // A clip is a video a channel normalised and took stills from, which its reference says by naming
    // them — an empty list where none could be taken. A video sent as it was names none and is no clip:
    // nothing bounds its size or says a provider can play it, so it is never sent, only landed.
    public static bool IsClip(AttachmentReference attachment) =>
        AttachmentKinds.IsVideo(attachment.MediaType) && attachment.Stills is not null;

    public static IReadOnlyList<AttachmentReference> Without(IReadOnlyList<AttachmentReference> attachments)
    {
        var stills = attachments
            .Where(IsClip)
            .SelectMany(clip => clip.Stills ?? [])
            .ToHashSet(StringComparer.Ordinal);
        return stills.Count == 0 ? attachments : attachments.Where(a => !stills.Contains(a.Id)).ToList();
    }
}