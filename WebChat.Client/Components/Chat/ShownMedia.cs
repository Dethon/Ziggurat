using Domain.DTOs.Channel;

namespace WebChat.Client.Components.Chat;

// What a tool call showed the model, in a chat's words: the pictures it looked at and the clips of the
// videos it read (ToolImages names both). One place for the header badge, the turn's strip and the
// call's section to count them the same way.
public static class ShownMedia
{
    public static bool IsClip(AttachmentReference shown) => AttachmentKinds.IsVideo(shown.MediaType);

    public static string Count(IReadOnlyList<AttachmentReference> shown)
    {
        var clips = shown.Count(IsClip);
        var pictures = shown.Count - clips;
        string[] parts =
        [
            .. pictures > 0 ? [Plural(pictures, "picture")] : Array.Empty<string>(),
            .. clips > 0 ? [Plural(clips, "video")] : Array.Empty<string>()
        ];
        return string.Join(" and ", parts);
    }

    public static string Section(IReadOnlyList<AttachmentReference> shown)
    {
        var clips = shown.Count(IsClip);
        var pictures = shown.Count - clips;
        return (pictures, clips) switch
        {
            (0, 1) => "Video",
            (0, _) => "Videos",
            (1, 0) => "Picture",
            (_, 0) => "Pictures",
            _ => "Pictures and video"
        };
    }

    // A picture's glyph wherever there is a picture; a camera's where everything shown is a clip.
    public static IconGlyph Glyph(IReadOnlyList<AttachmentReference> shown) =>
        shown.Count > 0 && shown.All(IsClip) ? Icons.Video : Icons.Image;

    private static string Plural(int count, string noun) => count == 1 ? $"1 {noun}" : $"{count} {noun}s";
}