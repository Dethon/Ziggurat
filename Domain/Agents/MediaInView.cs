namespace Domain.Agents;

// What a request's limits judge whole: a person's message with everything attached to it (CallId null),
// so a turn's photos are shown or named together, or one call's answer on its own, since judged together
// two reads of one round that fit only apart would both leave view before the model saw either.
internal sealed record MediaUnit(int Message, string? CallId, int Count, long Bytes, long ClipBytes, int Pages);

// Which of a conversation's pictures, clips and PDFs are out of view. Past a limit the oldest go, and
// down to half of it rather than to just under: whatever leaves changes the prompt where it sat, and at
// its limit a conversation that made room for one picture at a time missed the cache on nearly every
// request that followed a read.
//
// Read off the conversation alone, a message at a time from the first, with nothing remembered between
// sends: a message added later changes nothing decided before it, so every request until the next cut
// begins as the last one did.
internal static class MediaInView
{
    private const int KeptShare = 2;

    public static IReadOnlySet<(int Message, string? CallId)> Past(IEnumerable<MediaUnit> units, MediaLimits limits)
    {
        // Each limit takes out of view only what counts toward it: passing the clips' leaves the pictures.
        (Func<MediaUnit, long> Weigh, long Most)[] budgets =
        [
            (unit => unit.Count, limits.Pictures),
            (unit => unit.Bytes, limits.PictureBytes),
            (unit => unit.ClipBytes, limits.ReadClipBytes),
            (unit => unit.Pages, limits.ReadDocumentPages)
        ];

        // Lists changed in place: each message is judged by what the ones before it left in view.
        var inView = new List<MediaUnit>();
        var past = new HashSet<(int Message, string? CallId)>();
        foreach (var message in units.Where(unit => unit.Count > 0).GroupBy(unit => unit.Message))
        {
            inView.AddRange(message);
            foreach (var (weigh, most) in budgets)
            {
                if (inView.Sum(weigh) <= most)
                {
                    continue;
                }

                // The message just come is what the model has yet to see, so half is made of older ones,
                // and its own go only where it does not fit alone, the newest kept.
                drop(weigh, most / KeptShare, unit => unit.Message < message.Key);
                drop(weigh, most, _ => true);
            }
        }

        return past;

        void drop(Func<MediaUnit, long> weigh, long downTo, Func<MediaUnit, bool> among)
        {
            while (inView.Sum(weigh) > downTo && inView.FindIndex(unit => weigh(unit) > 0 && among(unit)) is >= 0 and var oldest)
            {
                past.Add((inView[oldest].Message, inView[oldest].CallId));
                inView.RemoveAt(oldest);
            }
        }
    }
}