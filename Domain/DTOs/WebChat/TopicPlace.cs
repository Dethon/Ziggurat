using System.Globalization;
using System.Numerics;

namespace Domain.DTOs.WebChat;

// Where a topic stands in one person's list, the greatest rank first. A topic they never moved ranks by when
// it began, so a new one opens at the head and nothing written to a topic moves it; one they moved takes a rank
// between its new neighbours'. A rank is the digits of a tick count, compared as text, with more digits after
// it where two neighbours leave no room: a number would run out of them, and the store's scripts write a
// number back with fourteen.
public readonly record struct TopicPlace(string Rank, string TopicId) : IComparable<TopicPlace>
{
    private const int TickDigits = 19;

    public static string RankOf(DateTimeOffset began) => began.UtcTicks.ToString($"D{TickDigits}", CultureInfo.InvariantCulture);

    // The rank that puts a topic straight after another, or at the head of the list after none. The list is in
    // its order and without the topic being moved. None where it does not hold the one named, or nothing at all.
    public static string? RankStraightAfter(IReadOnlyList<TopicPlace> list, string? afterTopicId)
    {
        if (afterTopicId is null)
        {
            return list.Count == 0 ? null : WholeTicks(list[0].Rank, 1);
        }

        var ranks = list.SkipWhile(place => place.TopicId != afterTopicId).Select(place => place.Rank).ToList();
        if (ranks.Count == 0)
        {
            return null;
        }

        // Nothing fits between two of one rank.
        return ranks.FirstOrDefault(rank => rank != ranks[0]) is { } below
            ? Between(ranks[0], below)
            : WholeTicks(ranks[0], -1);
    }

    // One tick past the outermost, so moving topics to an end again and again makes no rank longer. A topic begun
    // later still ranks above: ticks pass far faster than anybody moves one.
    private static string WholeTicks(string rank, int by) =>
        (Digits(rank, TickDigits) + by).ToString($"D{TickDigits}", CultureInfo.InvariantCulture);

    private static string Between(string above, string below)
    {
        var digits = Math.Max(above.Length, below.Length);
        var (upper, lower) = (Digits(above, digits), Digits(below, digits));
        if (upper - lower < 2)
        {
            digits++;
            (upper, lower) = (upper * 10, lower * 10);
        }

        return ((upper + lower) / 2).ToString($"D{digits}", CultureInfo.InvariantCulture);
    }

    private static BigInteger Digits(string rank, int count) =>
        BigInteger.Parse(rank.PadRight(count, '0')[..count], NumberStyles.None, CultureInfo.InvariantCulture);

    // Also a page's cursor: the place of the last row it listed.
    public override string ToString() => $"{Rank}:{TopicId}";

    public static TopicPlace? Parse(string? written) =>
        written?.IndexOf(':') is { } separator and > 0
            ? new TopicPlace(written[..separator], written[(separator + 1)..])
            : null;

    public int CompareTo(TopicPlace other) =>
        string.CompareOrdinal(Rank, other.Rank) is var byRank and not 0
            ? byRank
            : string.CompareOrdinal(TopicId, other.TopicId);
}