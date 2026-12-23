using Domain.Agents;
using Domain.DTOs.Channel;
using Domain.DTOs.FileSystem;
using Domain.DTOs.WebChat;
using Domain.Tools.FileSystem;
using Microsoft.Extensions.AI;

namespace Domain.Conversations;

// The pictures a tool's answer showed the model (a file_read of an image, a view_image, an MCP tool's
// image), the clip of a video or recording it read and a PDF it read, each by where its bytes rest for the model (the read-image store's key, ReadImageHydration's
// own rule) and by the reference a chat that draws tool calls keeps its copy under. The reference is a
// function of the conversation and the call alone, so the agent copying a picture as its answer streams
// and the history naming it on a reload name the same file, with nothing more kept on the line.
public static class ToolImages
{
    public sealed record Shown(string StoreKey, AttachmentReference Reference);

    private const int NameLength = 60;

    private const int MostStills = 8;

    public static IReadOnlyList<Shown> Of(FunctionResultContent result, string conversationId) =>
    [
        .. ReadImageHydration.Recognise(result.CallId, result.Result)
            .SelectMany(Files)
            .Select(x => new Shown(x.Key, new AttachmentReference
            {
                Id = $"{AttachmentEndpointPaths.ConversationDirectory(conversationId)}/tool-{Segment(x.Key)}",
                FileName = x.Name,
                MediaType = x.MediaType,
                SizeBytes = x.SizeBytes
            }))
    ];

    // The file an answer put in front of the person instead (file_show): none of the model's pictures, so
    // named and kept apart from them, under the key the tool stored it by.
    public static IReadOnlyList<Shown> ForThePerson(FunctionResultContent result, string conversationId) =>
        FsShownFileResult.TryRead(result.Result) is { ShownToPerson: true } file
            ?
            [
                new Shown(VfsFileShowTool.StoreKey(result.CallId), new AttachmentReference
                {
                    Id = $"{AttachmentEndpointPaths.ConversationDirectory(conversationId)}/shown-{Segment(result.CallId)}",
                    FileName = file.FileName,
                    MediaType = file.MediaType,
                    SizeBytes = file.SizeBytes ?? 0
                })
            ]
            : [];

    // A read is one file the model was shown, except a video read for a model that sees only pictures: no
    // clip was made of it, and the model was shown its stills, so the chat shows them, and plays the sound
    // it was played with them.
    private static IEnumerable<(string Key, string Name, string MediaType, long SizeBytes)> Files(ReadImageReference read) =>
        ReadImageHydration.StillsAlone(read)
            ? [.. SpreadOver(ReadImageHydration.StillKeys(read).Select((key, index) =>
                (key, $"{Stem(read, "video")}-{index + 1}.jpg", "image/jpeg", read.Window!.StillBytes / Math.Max(1, read.Window.Stills))).ToList()), .. SoundOf(read)]
            : [(ReadImageHydration.StoreKey(read), FileNameOf(read), read.MediaType ?? "image/png", read.SizeBytes)];

    private static IEnumerable<(string Key, string Name, string MediaType, long SizeBytes)> SoundOf(ReadImageReference read) =>
        read.Window is { SoundBytes: > 0 and var bytes }
            ? [(ReadImageHydration.SoundKey(read.CallId), $"{Stem(read, "video")}.mp3", "audio/mpeg", bytes)]
            : [];

    // A read may show the model dozens of frames, and each one drawn is copied to the channel first.
    private static IEnumerable<T> SpreadOver<T>(IReadOnlyList<T> stills)
    {
        var drawn = Math.Min(MostStills, stills.Count);
        return Enumerable.Range(0, drawn).Select(index => stills[index * stills.Count / drawn]);
    }

    private static string Stem(ReadImageReference read, string otherwise) =>
        Path.GetFileNameWithoutExtension(read.Name.TrimEnd('/')) is { Length: > 0 } stem ? stem : otherwise;

    // A call id is the provider's; the store keeps each file in a directory named by the reference.
    private static string Segment(string key)
    {
        var safe = new string([.. key.Select(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.' ? c : '-')]);
        return safe.Length <= 120 ? safe : safe[..120];
    }

    // A file read is named by its own file; a page's picture by the label the model chose it by; a
    // video read by its file too, as the MP4 the model was shown, whatever the file was; a recording as
    // the MP3 it was played as; a PDF as itself, the file it was sent as.
    private static string FileNameOf(ReadImageReference read)
    {
        if (read.Origin == ReadImageOrigin.Audio)
        {
            return $"{Stem(read, "recording")}.mp3";
        }

        if (read.Origin == ReadImageOrigin.Video)
        {
            return $"{Stem(read, "video")}.mp4";
        }

        if (read.Origin == ReadImageOrigin.Document)
        {
            return Path.GetFileName(read.Name.TrimEnd('/')) is { Length: > 0 } document ? document : "document.pdf";
        }

        if (read.Origin == ReadImageOrigin.Mount)
        {
            return Path.GetFileName(read.Name.TrimEnd('/')) is { Length: > 0 } file ? file : "image";
        }

        var label = read.Name.Trim();
        var name = label.Length <= NameLength ? label : label[..NameLength].TrimEnd();
        return $"{(name.Length > 0 ? name : "image")}{ExtensionOf(read.MediaType)}";
    }

    private static string ExtensionOf(string? mediaType) => mediaType switch
    {
        "image/png" => ".png",
        "image/jpeg" => ".jpg",
        "image/webp" => ".webp",
        "image/gif" => ".gif",
        _ => ""
    };
}