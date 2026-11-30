using System.Text;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.FileSystem;

namespace Domain.Tools.FileSystem;

// A file whole off a mount already resolved, up to a ceiling: its bytes where the mount has them, else the text it
// renders. The bytes are the file as it is, never the text read's numbered and paginated lines. A file past the
// ceiling is let go the moment the read passes it, the rest never asked for. What the bridge serves a command's read
// (VfsCall) and what a mocked edit is judged against (MockedBackend).
internal abstract record WholeFile
{
    private WholeFile()
    {
    }

    public sealed record Read(byte[] Bytes) : WholeFile;

    public sealed record TooLarge : WholeFile;

    public sealed record Refused(ToolErrorResult Error) : WholeFile;

    public static async Task<WholeFile> ReadAsync(FileSystemResolution resolution, long maxBytes, CancellationToken ct)
    {
        try
        {
            using var bytes = new MemoryStream();
            await foreach (var chunk in resolution.Backend.ReadChunksAsync(resolution.RelativePath, ct))
            {
                if (bytes.Length + chunk.Length > maxBytes)
                {
                    return new TooLarge();
                }

                bytes.Write(chunk.Span);
            }

            return new Read(bytes.ToArray());
        }
        catch (NotSupportedException)
        {
            return await TextAsync(resolution, maxBytes, ct);
        }
        catch (FileSystemOperationException ex) when (ex.Error.ErrorCode == ToolError.Codes.UnsupportedOperation)
        {
            return await TextAsync(resolution, maxBytes, ct);
        }
        catch (FileSystemOperationException ex)
        {
            return new Refused(ex.Error);
        }
    }

    private static async Task<WholeFile> TextAsync(FileSystemResolution resolution, long maxBytes, CancellationToken ct)
    {
        if (!(await resolution.Backend.ReadAsync(resolution.RelativePath, null, null, ct)).TryGetValue(out var text, out var error))
        {
            return new Refused(error);
        }

        var bytes = Encoding.UTF8.GetBytes(text.Content);
        return bytes.LongLength > maxBytes ? new TooLarge() : new Read(bytes);
    }
}