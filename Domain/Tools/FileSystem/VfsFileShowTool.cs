using System.ComponentModel;
using System.Text.Json.Nodes;
using Domain.Contracts;
using Domain.DTOs.FileSystem;
using Microsoft.Extensions.AI;

namespace Domain.Tools.FileSystem;

// Puts a file in front of the person the turn is for, as the file it is: their chat keeps a copy to
// open or download, Telegram is sent it. The bytes rest where a read's do, under a key of their own
// beside the call's, until the reply that carries this call's answer hands them to each channel
// (ReplyDispatcher); the model is shown nothing.
public class VfsFileShowTool(IVirtualFileSystemRegistry registry, ReadImageSupport? files = null)
{
    public const string Key = "show";
    public const string Name = "file_show";

    // Under the 30 MB a channel server takes in one call, once the bytes are base64, and under what the
    // chat keeps of one file.
    public const long MaxBytes = 20L * 1024 * 1024;

    public const string ToolDescription = """
        Shows the person a file: it appears in their chat as the file itself, to open or download (on Telegram it is sent as a photo or a document).
        Use it when they ask to see or be sent a file, or when what you made is a file they will want (a report, a picture, an export). Any file a mount holds can be shown, up to 20 MB.
        You are shown nothing by it: to look at a file yourself, read it. Do not paste a file's contents into your answer when showing it is what was asked.
        """;

    private const string NoStoreNote =
        "This host cannot show the person a file, so it was not shown. Say so, and say where the file is.";

    private const string NoCallNote =
        "This call did not run inside a conversation's tool call, so there was nobody to show the file to.";

    private const string NoChannelNote =
        "This conversation's channel cannot show a file, so it was not shown. Say so, and say where the file is.";

    private const string EmptyFileNote = "The file is empty, zero bytes, so there is nothing to show.";

    public static string StoreKey(string callId) => $"{callId}#shown";

    [Description(ToolDescription)]
    public async Task<JsonNode> RunAsync(
        [Description("Virtual path to the file (e.g., /sandbox/out/report.pdf)")]
        string filePath,
        AIFunctionArguments? arguments = null,
        CancellationToken cancellationToken = default)
    {
        if (!registry.Resolve(filePath, arguments).TryGetValue(out var resolution, out var unresolved))
        {
            return unresolved.ToNode();
        }

        var mediaType = MediaTypeFor(filePath);
        JsonNode envelope(long? sizeBytes, string? refusal) => FsResultContract.ToNode(
            new FsShownFileResult
            {
                FilePath = filePath,
                FileName = Path.GetFileName(filePath.TrimEnd('/')),
                MediaType = mediaType,
                SizeBytes = sizeBytes,
                ShownToPerson = refusal is null,
                Note = refusal
            });

        // Everything decidable without the bytes is decided before the first one crosses the wire.
        var support = files ?? ReadImageSupport.None;
        var callId = support.CurrentCallId();
        var conversationId = support.CurrentConversationId();
        if (support.Store is not { } store)
        {
            return envelope(null, NoStoreNote);
        }

        if (callId is null || conversationId is null)
        {
            return envelope(null, NoCallNote);
        }

        if (arguments?.Context?.TryGetValue(PersonFiles.ContextKey, out var view) == true
            && view is PersonFiles channel && !await channel.TakenAsync(cancellationToken))
        {
            return envelope(null, NoChannelNote);
        }

        var stated = await MountBytes.StatSizeAsync(resolution, cancellationToken);
        if (stated == 0)
        {
            return envelope(0, EmptyFileNote);
        }

        if (stated > MaxBytes)
        {
            return envelope(stated, OverCeilingNote(stated.Value, exact: true));
        }

        var read = await MountBytes.ReadCappedAsync(resolution, MaxBytes, "a file to show", cancellationToken);
        if (!read.TryGetValue(out var capped, out var unreadable))
        {
            return unreadable.ToNode();
        }

        if (capped.TotalBytes == 0)
        {
            return envelope(0, EmptyFileNote);
        }

        if (capped.Bytes is null)
        {
            return envelope(capped.TotalBytes, OverCeilingNote(capped.TotalBytes, exact: false));
        }

        await store.PutAsync(
            conversationId, StoreKey(callId),
            new ReadImage { VirtualPath = filePath, MediaType = mediaType, Bytes = capped.Bytes },
            cancellationToken);
        return envelope(capped.TotalBytes, refusal: null);
    }

    private static string OverCeilingNote(long size, bool exact) =>
        $"The file is {(exact ? "" : "at least ")}{size} bytes, over the 20 MB a file can be shown at. "
        + "It was not shown: say where it is, or make a smaller one.";

    // By the name alone, as every read decides a file's kind. What a chat opens in place is named as it
    // is; anything else is a download, whatever it holds.
    public static string MediaTypeFor(string path) =>
        ImageFileKinds.MediaTypeFor(path)
        ?? VideoFileKinds.MediaTypeFor(path)
        ?? AudioFileKinds.MediaTypeFor(path)
        ?? DocumentFileKinds.MediaTypeFor(path)
        ?? _otherKinds.GetValueOrDefault(Path.GetExtension(path), "application/octet-stream");

    private static readonly Dictionary<string, string> _otherKinds = new(StringComparer.OrdinalIgnoreCase)
    {
        [".txt"] = "text/plain",
        [".log"] = "text/plain",
        [".md"] = "text/markdown",
        [".csv"] = "text/csv",
        [".html"] = "text/html",
        [".htm"] = "text/html",
        [".json"] = "application/json",
        [".xml"] = "application/xml",
        [".zip"] = "application/zip",
        [".svg"] = "image/svg+xml",
        [".docx"] = "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        [".xlsx"] = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        [".pptx"] = "application/vnd.openxmlformats-officedocument.presentationml.presentation",
        [".epub"] = "application/epub+zip"
    };
}