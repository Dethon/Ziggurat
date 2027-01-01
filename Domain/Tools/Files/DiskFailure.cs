using System.Text.RegularExpressions;
using Domain.DTOs.FileSystem;

namespace Domain.Tools.Files;

// What the disk says as it fails quotes the whole path, which is the server's place for it and no path of the caller's.
public static partial class DiskFailure
{
    public static string Said(Exception failure) => QuotedPath.Replace(failure.Message, "").TrimEnd('.');

    // A file read, or what kept it from being, under the name its caller has for it.
    public static FsResult<T> Reading<T>(string name, Func<FsResult<T>> read) where T : class =>
        Of($"'{name}' could not be read.", read);

    public static FsResult<T> Of<T>(string failed, Func<FsResult<T>> act) where T : class
    {
        try
        {
            return act();
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException and not FileSystemOperationException)
        {
            return FsError.Fail<T>(ToolError.CodeFor(ex), failed, $"{Said(ex)}.");
        }
    }

    [GeneratedRegex("( :)? '.*'", RegexOptions.Singleline)]
    private static partial Regex QuotedPath { get; }
}