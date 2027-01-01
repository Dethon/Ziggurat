using System.Text.RegularExpressions;

namespace Domain.Tools.Mail.Reading;

// Characters nobody sees: they pad the preview of a newsletter, split a word a filter looks for, turn the text round, or
// spell a whole message to a model alone.
public static partial class UnseenText
{
    public static string Without(string text) => Padding().Replace(Joiners().Replace(Unseen().Replace(text, ""), ""), " ");

    [GeneratedRegex(
        @"[\p{Cc}-[\n\t]]|[\u00AD\u034F\u061C\u115F\u1160\u180E\u200B\u200E\u200F\u202A-\u202E\u2060-\u206F\u3164\uFE00-\uFE0E\uFEFF\uFFA0\uFFF9-\uFFFB\uFDD0-\uFDEF]|\uDB40[\uDC00-\uDFFF]")]
    private static partial Regex Unseen();

    // Between letters, or within an emoji, they are part of what is written.
    [GeneratedRegex(@"(?<![\p{L}\p{M}\p{So}\p{Cs}\uFE0F])[\u200C\u200D]+|[\u200C\u200D]+(?![\p{L}\p{M}\p{So}\p{Cs}])")]
    private static partial Regex Joiners();

    [GeneratedRegex(@"[\u00A0\u2000-\u200A\u202F\u205F\u3000]+")]
    private static partial Regex Padding();
}