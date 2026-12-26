using Domain.DTOs;
using Domain.DTOs.FileSystem;
using Domain.Tools.Text;

namespace Domain.Tools.FileSystem;

// Applying a list of text edits to a rendered file, for the virtual mounts whose "file" is a
// record rendered on read (TextEditMatching.First). The watch and schedule mounts run the whole loop
// through `Apply`; the print queue keeps its own and shares only `ReplaceFirstOrAll`.
// One edit replaces its first occurrence, or every one when it says so, and reports how many it
// touched — an edit whose text is not there is the caller's error, said by name.
public static class TextEdits
{
    public sealed record Applied(string Text, IReadOnlyList<FsEditDetail> Details)
    {
        public int Total => Details.Sum(d => d.OccurrencesReplaced);
    }

    // `spelling` says whose the text is, for a file whose record was written by somebody else's words: told beside
    // what the file says there, or the file is to be read again where nothing in it is close.
    public static FsResult<Applied> Apply(string text, IReadOnlyList<TextEdit> edits, string? spelling = null)
    {
        var details = new List<FsEditDetail>();
        foreach (var edit in edits)
        {
            var count = Count(text, edit.OldString);
            if (count == 0)
            {
                var closest = ClosestText.Hint(text, edit.OldString, afterOtherEdits: details.Count > 0);
                return FsError.Fail<Applied>(
                    ToolError.Codes.InvalidArgument,
                    $"Text not found: '{edit.OldString}'",
                    spelling is null ? closest : $"{spelling} {closest ?? "Read the file again and use its exact text."}");
            }

            var replaced = edit.ReplaceAll ? count : 1;
            text = ReplaceFirstOrAll(text, edit.OldString, edit.NewString, edit.ReplaceAll);
            // A rendered record has no stable line to name, so the range is the whole file.
            details.Add(new FsEditDetail { OccurrencesReplaced = replaced, AffectedLines = new FsLineRange { Start = 1, End = text.Split('\n').Length } });
        }

        return new FsResult<Applied>.Ok(new Applied(text, details));
    }

    // The edits laid over a text as a mount that edits by `matching` lays them, for a judge that is not that mount
    // (a mocked call): how many each replaced, or why the mount would refuse them — the disk's edit refuses none at
    // all, a rendered record's takes it as the nothing it changes.
    public static FsResult<IReadOnlyList<FsEditDetail>> Judge(TextEditMatching matching, string text, IReadOnlyList<TextEdit> edits)
    {
        if (matching == TextEditMatching.First)
        {
            return Apply(text, edits).TryGetValue(out var applied, out var refused)
                ? new FsResult<IReadOnlyList<FsEditDetail>>.Ok(applied.Details)
                : new FsResult<IReadOnlyList<FsEditDetail>>.Err(refused);
        }

        if (edits.Count == 0)
        {
            return FsError.Invalid<IReadOnlyList<FsEditDetail>>(TextEditTool.NoEditsMessage);
        }

        return TextEditTool.Apply(text, edits).TryGetValue(out var edited, out var unmatched)
            ? new FsResult<IReadOnlyList<FsEditDetail>>.Ok(edited.Edits)
            : new FsResult<IReadOnlyList<FsEditDetail>>.Err(unmatched);
    }

    private static int Count(string text, string value) =>
        value.Length == 0 ? 0 : (text.Length - text.Replace(value, "", StringComparison.Ordinal).Length) / value.Length;

    public static string ReplaceFirstOrAll(string text, string oldValue, string newValue, bool all)
    {
        if (all)
        {
            return text.Replace(oldValue, newValue, StringComparison.Ordinal);
        }

        var index = text.IndexOf(oldValue, StringComparison.Ordinal);
        return index < 0 ? text : text[..index] + newValue + text[(index + oldValue.Length)..];
    }
}