using Domain.DTOs.Channel;

namespace WebChat.Client.Components.Chat;

// What a tool call showed the model, in a chat's words: the pictures it looked at and the clips of the
// videos and recordings it read (ToolImages names them all). One place for the header badge, the turn's
// strip and the call's section to count them the same way.
public static class ShownMedia
{
    public static bool IsClip(AttachmentReference shown) => AttachmentKinds.IsVideo(shown.MediaType);

    public static bool IsRecording(AttachmentReference shown) => AttachmentKinds.IsRecording(shown.MediaType);

    public static string Count(IReadOnlyList<AttachmentReference> shown) =>
        Listed(Kinds(shown).Select(kind => kind.Count == 1 ? $"1 {kind.Noun}" : $"{kind.Count} {kind.Noun}s").ToList());

    // A single kind is named by its count; a mix by its kinds, a video's always singular as footage is.
    public static string Section(IReadOnlyList<AttachmentReference> shown)
    {
        var kinds = Kinds(shown);
        var named = kinds is [var only]
            ? only.Count == 1 ? only.Noun : $"{only.Noun}s"
            : Listed(kinds.Select(kind => kind.Noun == "video" ? "video" : $"{kind.Noun}s").ToList());
        return named.Length == 0 ? "" : char.ToUpperInvariant(named[0]) + named[1..];
    }

    // A picture's glyph wherever there is a picture or a mix; a kind's own where everything is of it.
    public static IconGlyph Glyph(IReadOnlyList<AttachmentReference> shown) =>
        shown.Count == 0 ? Icons.Image
        : shown.All(IsClip) ? Icons.Video
        : shown.All(IsRecording) ? Icons.Audio
        : Icons.Image;

    private static List<(string Noun, int Count)> Kinds(IReadOnlyList<AttachmentReference> shown)
    {
        var clips = shown.Count(IsClip);
        var recordings = shown.Count(IsRecording);
        return new List<(string Noun, int Count)>
            {
                ("picture", shown.Count - clips - recordings), ("video", clips), ("recording", recordings)
            }
            .Where(kind => kind.Count > 0)
            .ToList();
    }

    private static string Listed(IReadOnlyList<string> words) => words.Count switch
    {
        0 => "",
        1 => words[0],
        _ => $"{string.Join(", ", words.Take(words.Count - 1))} and {words[^1]}"
    };
}