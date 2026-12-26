using Domain.Contracts;
using Domain.Tools.Web.Vfs;
using Microsoft.Playwright;

namespace Infrastructure.Clients.Browser;

// The files a page is given: they are the conversation's own (/web) or the call is refused before the page is
// touched. A file of another mount is brought there by the agent as it sends the call (WebActionTool.UploadedFiles),
// so whatever is not there is no file of the session's.
internal static class PageUploads
{
    private const int ChooserTimeoutMs = 5000;

    // Null once given; otherwise why the element was given none.
    public static async Task<WebActionResult?> GiveAsync(
        WebActionRequest request, BoundedPage page, AccessibilitySnapshotService.RefTarget target, WebFileArea? area)
    {
        if (area is null)
        {
            return refused("This browser keeps no files, so it has none to give a page.");
        }

        var named = (request.Value ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (named.Length == 0)
        {
            return refused("upload takes in value the path of a file, or several, one a line.");
        }

        var found = named.Select(spelled => (Spelled: spelled, OnDisk: area.Resolve(spelled))).ToList();
        if (found.Where(file => file.OnDisk is null).Select(file => file.Spelled).ToList() is { Count: > 0 } missing)
        {
            return refused(
                $"{string.Join(", ", missing)} {(missing.Count == 1 ? "is not a file" : "are not files")} in "
                + $"{WebFileAreas.MountPoint} or on another mount of this conversation. Name a file by its whole path, "
                + "from its mount, as the file tools give it.");
        }

        var files = found.Select(file => file.OnDisk!).ToList();
        // "field" for a file field that takes one, "fields" for one that takes several, else "".
        var field = await target.Frame.EvaluateAllAsync<string>(
            target.Locator, "([el]) => el?.matches('input[type=file]') ? (el.multiple ? 'fields' : 'field') : ''");
        if (field.Length > 0)
        {
            if (files.Count > 1 && field == "field")
            {
                return takesOne();
            }

            await target.Locator.SetInputFilesAsync(files, new() { Timeout = PlaywrightWebBrowser.GestureTimeoutMs });
            return null;
        }

        // Most sites hide the field and show a button of their own: the chooser its click opens takes the files.
        var asked = page.Playwright.WaitForFileChooserAsync(new() { Timeout = ChooserTimeoutMs });
        try
        {
            await target.Locator.ClickAsync(new() { Force = request.Force, Timeout = PlaywrightWebBrowser.GestureTimeoutMs });
        }
        catch
        {
            // The click is what failed and what is told; the wait it leaves behind is not to go unobserved.
            _ = asked.ContinueWith(
                left => left.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            throw;
        }

        IFileChooser chooser;
        try
        {
            chooser = await asked;
        }
        catch (TimeoutException)
        {
            return refused(
                $"{request.Ref} was clicked and asked for no file, so it is not where this page takes one. "
                + "Call web_snapshot to see what the click did; a file field is listed with [type=file].");
        }

        if (files.Count > 1 && !chooser.IsMultiple)
        {
            return takesOne();
        }

        await chooser.SetFilesAsync(files);
        return null;

        WebActionResult refused(string why) => new(
            request.SessionId, WebActionStatus.InvalidRequest, page.Url, false, null, why);

        WebActionResult takesOne() => refused($"{request.Ref} takes one file, and {files.Count} were named.");
    }
}