namespace Domain.Agents;

// What the bytes a call showed rest under in the read-image store, beside its conversation's id. In the
// history the answers name no key: whoever reads one builds it again from the call and what the answer says
// (ToolResult), so none of these may change while a kept conversation has bytes to find.
internal static class ReadImageKey
{
    // The one file the call read off a mount: a picture, a clip, a recording, a PDF.
    public static string File(string callId) => callId;

    // One of several: a page's picture by its number in the answer, a video's still by its place.
    public static string Numbered(string callId, int number) => $"{callId}#{number}";

    // A video's sound, where it was kept apart from the picture.
    public static string Sound(string callId) => $"{callId}#sound";

    // The file it put in front of the person, which the model is shown nothing of.
    public static string ForThePerson(string callId) => $"{callId}#shown";
}