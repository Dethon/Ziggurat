using Domain.Contracts;
using Domain.Tools.Web.Vfs;
using Microsoft.Playwright;

namespace Infrastructure.Clients.Browser;

// The browser's side of the conversation's files (/web): where a file a page hands over is kept, and
// where a file a page is to be given is found. A browser given no areas keeps nothing and gives nothing.
internal sealed class PageFiles(WebFileAreas? areas, TimeSpan downloadLimit)
{
    public static readonly TimeSpan DefaultDownloadLimit = TimeSpan.FromSeconds(60);

    private const int CopyBufferBytes = 81920;

    public WebFileArea? AreaOf(string sessionId) => areas?.For(sessionId);

    // Never throws: it runs off a page event, and whatever went wrong is the download's own account.
    public async Task<PageDownload> KeepAsync(string sessionId, IDownload download)
    {
        var told = new PageDownload(download.SuggestedFilename, download.Url);
        string? path = null;
        try
        {
            if (AreaOf(sessionId) is not { } area)
            {
                await download.CancelAsync();
                return told;
            }

            var room = area.Room;
            path = area.PathFor(download.SuggestedFilename);
            using var deadline = new CancellationTokenSource(downloadLimit);

            // The stream opens once the browser has the whole file, so the bound is on the download itself.
            await using var from = await download.CreateReadStreamAsync().WaitAsync(deadline.Token);
            if (from is null)
            {
                return told with { NotKept = $"the download failed ({await download.FailureAsync() ?? "no reason given"})" };
            }

            long copied;
            await using (var to = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                copied = await CopyAsync(from, to, room, deadline.Token);
            }

            if (copied > room)
            {
                File.Delete(path);
                return told with
                {
                    NotKept = $"it would not fit: {WebFileAreas.MountPoint} has {Megabytes(room)} MB of room left for this "
                              + "conversation. Delete or copy out what is there, then ask the page for it again"
                };
            }

            return told with { Path = area.Told(path), Bytes = copied };
        }
        catch (OperationCanceledException)
        {
            await StopAsync(download);
            Discard(path);
            return told with { NotKept = $"it had not arrived after {downloadLimit.TotalSeconds:0} seconds, and was stopped" };
        }
        catch (Exception ex) when (ex is PlaywrightException or IOException or UnauthorizedAccessException)
        {
            // Gone with its page or its browser, or a disk that would not take it.
            Discard(path);
            return told with { NotKept = "the download did not finish" };
        }
        finally
        {
            await ForgetAsync(download);
        }
    }

    // One byte past the room, so a file of exactly the room is told from one over it.
    private static async Task<long> CopyAsync(Stream from, Stream to, long room, CancellationToken ct)
    {
        var buffer = new byte[CopyBufferBytes];
        long copied = 0;
        while (copied <= room && await from.ReadAsync(buffer, ct) is > 0 and var read)
        {
            await to.WriteAsync(buffer.AsMemory(0, read), ct);
            copied += read;
        }

        return copied;
    }

    private static string Megabytes(long bytes) => (bytes / (1024.0 * 1024.0)).ToString("0.#");

    private static void Discard(string? path)
    {
        if (path is not null && File.Exists(path))
        {
            File.Delete(path);
        }
    }

    internal static async Task StopAsync(IDownload download)
    {
        try
        {
            await download.CancelAsync();
        }
        catch (PlaywrightException)
        {
            // Already over, or gone with its page.
        }
    }

    // The browser's own copy sits on its disk until the context closes, where nothing reads it.
    private static async Task ForgetAsync(IDownload download)
    {
        try
        {
            await download.DeleteAsync();
        }
        catch (PlaywrightException)
        {
            // Never finished, or gone with its page.
        }
    }
}