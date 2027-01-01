using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Domain.DTOs.FileSystem;
using Domain.Tools.FileSystem;

namespace Domain.Tools.Mail.Vfs;

// What a search of mail asks for, and where its words are in a message that holds them. The provider finds the messages,
// by whole words or how they begin and whatever the accents; the lines shown are found here, in what message.md says.
internal static class MailSearch
{
    // A message is one answer, however often it says a word.
    private const int MostLines = 3;

    // Asked in one question to the provider.
    private const int MostWords = 20;

    // Each with a letter or a digit in it: the rest means nothing to a search.
    public static IReadOnlyList<string> WordsOf(string query) =>
    [
        .. query.Split(default(char[]), StringSplitOptions.RemoveEmptyEntries)
            .Select(word => word.Trim([.. word.Where(c => !char.IsLetterOrDigit(c))]))
            .Where(word => word.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(MostWords)
    ];

    // The first lines of a message's file that hold one of the words. Where none does they are in what came attached or in
    // what it quotes, and its subject says which message it is.
    public static IReadOnlyList<FsSearchMatch> LinesIn(string file, IReadOnlyList<string> words, int contextLines)
    {
        var lines = file.Split('\n');
        var matcher = new Regex(
            $@"(?<![\p{{L}}\p{{N}}])(?:{string.Join('|', words.Select(word => Regex.Escape(WithoutAccents(word))))})",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        var found = lines.Index()
            .Where(line => !IsOurs(line.Item))
            .Select(line => (line.Index, Match: matcher.Match(WithoutAccents(line.Item))))
            .Where(line => line.Match.Success)
            .Take(MostLines)
            .Select(line => VfsContentSearch.BuildMatch(lines, line.Index, line.Match, contextLines))
            .ToList();
        return found.Count > 0
            ? found
            : [.. lines.Index()
                .Where(line => line.Item.StartsWith("Subject: ", StringComparison.Ordinal))
                .Take(1)
                .Select(line => VfsContentSearch.BuildMatch(lines, line.Index, Match.Empty, contextLines: 0))];
    }

    // Words of the file's own, which its sender did not write.
    private static bool IsOurs(string line) =>
        line.StartsWith("--- ~k", StringComparison.Ordinal) || line.StartsWith("Directory: /", StringComparison.Ordinal);

    // As long as the line was, so a place in one is the same place in the other.
    private static string WithoutAccents(string line) => string.Concat(line.Select(letter =>
        letter < 128 || char.IsSurrogate(letter) ? letter
        : letter.ToString().Normalize(NormalizationForm.FormD) is [var plain, .. var marks]
          && marks.All(mark => char.GetUnicodeCategory(mark) == UnicodeCategory.NonSpacingMark) ? plain
        : letter));
}