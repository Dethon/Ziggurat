using System.Text.RegularExpressions;
using Domain.DTOs;
using Domain.DTOs.FileSystem;

namespace Domain.Tools.FileSystem;

// Shared line-oriented content search for virtual filesystem backends (Home Assistant, scheduling)
// so fs_search behaves identically across filesystems: regex/literal matching, per-file match
// capping with truncation, context lines, and Content vs FilesOnly output shape.
internal static class VfsContentSearch
{
    private const int MaxMatchCharacters = 200;
    private const int MaxContextCharacters = 100;
    private const string Cut = "...";

    // A line is as long as whatever wrote it made it — a generated file is often a single one — so
    // what is reported of it is bounded, and for the line that matched, is what surrounds the match.
    public static string MatchedLine(string line, Match match)
    {
        if (line.Length <= MaxMatchCharacters)
        {
            return line;
        }

        var lead = Math.Max(0, MaxMatchCharacters - match.Length) / 2;
        var start = Math.Clamp(match.Index - lead, 0, line.Length - MaxMatchCharacters);
        var end = start + MaxMatchCharacters;
        return (start > 0 ? Cut : "") + line[start..end] + (end < line.Length ? Cut : "");
    }

    public static string ContextLine(string line) =>
        line.Length > MaxContextCharacters ? line[..MaxContextCharacters] + Cut : line;

    public static (List<FsSearchMatch> Matches, bool More) FindMatches(
        string[] lines, Regex matcher, int contextLines, int limit)
    {
        var hits = lines
            .Select((text, index) => (Match: matcher.Match(text), Index: index))
            .Where(l => l.Match.Success)
            .ToList();
        var taken = hits
            .Take(limit)
            .Select(l => BuildMatch(lines, l.Index, l.Match, contextLines))
            .ToList();
        return (taken, hits.Count > limit);
    }

    public static FsSearchFileResult BuildFileResult(
        string file, IReadOnlyList<FsSearchMatch> matches, VfsTextSearchOutputMode outputMode) =>
        outputMode == VfsTextSearchOutputMode.FilesOnly
            ? new FsSearchFileResult { File = file, MatchCount = matches.Count }
            : new FsSearchFileResult { File = file, Matches = matches };

    // Matches a bare file name against a simple glob (* and ?). Used to gate which file(s) a backend
    // exposes as searchable against a caller-supplied filePattern.
    //
    // The pattern is the caller's, so it is as untrusted as the query and gets the same two
    // guards: compiled once under a bounded match timeout — `*a*a*a…b` over a long file name
    // backtracks past any deadline otherwise — and a pattern that cannot compile answers the
    // invalid-argument envelope instead of throwing out of fs_search.
    public static FsResult<Func<string, bool>> CompileFilePattern(string? filePattern, TimeSpan matchTimeout)
    {
        if (string.IsNullOrEmpty(filePattern))
        {
            return new FsResult<Func<string, bool>>.Ok(_ => true);
        }

        var pattern = "^" + Regex.Escape(filePattern).Replace("\\*", "[^/]*").Replace("\\?", ".") + "$";
        try
        {
            var matcher = new Regex(pattern, RegexOptions.IgnoreCase, matchTimeout);
            return new FsResult<Func<string, bool>>.Ok(matcher.IsMatch);
        }
        catch (ArgumentException ex)
        {
            return FsError.Invalid<Func<string, bool>>($"Invalid filePattern '{filePattern}': {ex.Message}");
        }
    }

    private static FsSearchMatch BuildMatch(string[] lines, int index, Match match, int contextLines)
    {
        var text = MatchedLine(lines[index], match);
        if (contextLines <= 0)
        {
            return new FsSearchMatch { Line = index + 1, Text = text };
        }

        var before = lines.Take(index).TakeLast(contextLines).Select(ContextLine).ToList();
        var after = lines.Skip(index + 1).Take(contextLines).Select(ContextLine).ToList();
        var hasContext = before.Count > 0 || after.Count > 0;
        return new FsSearchMatch
        {
            Line = index + 1,
            Text = text,
            Context = hasContext ? new FsSearchContext { Before = before, After = after } : null
        };
    }
}