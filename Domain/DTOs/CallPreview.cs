using JetBrains.Annotations;

namespace Domain.DTOs;

// What a call would do, for the person asked about it: read by its mount off what the call would do it to, and never told
// in the model's words. Does is one line; Facts are the short ones under it, by name; Text is what is long.
[PublicAPI]
public sealed record CallPreview(string Does, IReadOnlyList<CallPreviewFact> Facts)
{
    public string? Text { get; init; }

    // How many characters of the text are not here.
    public int LeftOut { get; init; }

    // As much of it as a message of this many characters holds: the facts before the text, and what does not fit said.
    public CallPreview Within(int characters)
    {
        var left = Math.Max(0, characters - Does.Length);
        var facts = new List<CallPreviewFact>();
        foreach (var fact in Facts)
        {
            var (value, cut) = Cut(fact.Value, Math.Max(0, left - fact.Name.Length));
            facts.Add(fact with { Value = cut == 0 ? value : $"{value}… {NotShown(cut)}".TrimStart('…', ' ') });
            left -= Math.Min(left, fact.Name.Length + value.Length);
        }

        var (text, over) = Cut(Text ?? "", left);
        return this with { Facts = facts, Text = Text is null ? null : text, LeftOut = LeftOut + over };
    }

    public static string NotShown(int characters) => $"[{characters:N0} more characters are not shown]";

    private static (string Kept, int Over) Cut(string whole, int most)
    {
        var kept = most >= whole.Length ? whole.Length : most > 0 && char.IsHighSurrogate(whole[most - 1]) ? most - 1 : most;
        return (whole[..kept], whole.Length - kept);
    }

    // It quotes what is somebody's own.
    public override string ToString() => nameof(CallPreview);
}

[PublicAPI]
public sealed record CallPreviewFact(string Name, string Value)
{
    public override string ToString() => nameof(CallPreviewFact);
}