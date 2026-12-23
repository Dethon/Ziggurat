namespace Domain.Agents;

// The most pictures, clips and PDF pages one request carries. Past any of them the oldest go as
// placeholders (MediaInView).
public sealed record MediaLimits
{
    public static MediaLimits Default { get; } = new();

    // Of pictures, clips and PDFs together, each one of them.
    public int Pictures { get; init; } = 100;

    // A request is uploaded whole on every tool round, and each megabyte is waited for on each.
    public long PictureBytes { get; init; } = 20L * 1024 * 1024;

    // Clips of videos the model read, within the pictures' bytes: a long video read a stretch at a time
    // stacks one per round.
    public long ReadClipBytes { get; init; } = 8L * 1024 * 1024;

    // Pages of PDFs the model read: each is sent whole.
    public int ReadDocumentPages { get; init; } = 100;

    // The largest single picture: a vendor that takes none larger refuses the whole request over one, on
    // every turn it is still in view. Such a picture is named to the model and weighs nothing.
    public long OnePictureBytes { get; init; } = long.MaxValue;

    // And the longest side of any picture, in pixels, once a conversation has had more than so many: Claude
    // takes a larger one among a few, and among many refuses the whole request over it.
    public int ManyPictures { get; init; } = int.MaxValue;
    public int EdgeAmongMany { get; init; } = int.MaxValue;

    // What a vendor's own models take instead, by the vendor's part of a model's id (openai/…). These are
    // the limits of every model not named here, whose requests any of dozens of hosts may answer.
    public IReadOnlyDictionary<string, MediaLimits> ByVendor { get; init; } = new Dictionary<string, MediaLimits>();

    // And what a model takes on a household's ChatGPT plan, whichever its vendor, where each request says
    // only what is new: a picture is uploaded and waited for once there, not on every round.
    public MediaLimits? OnChatGptPlan { get; init; }

    // Every limit a model of this deployment is held to: what is past all of them is shown to none.
    internal IEnumerable<MediaLimits> Every =>
        OnChatGptPlan is { } plan ? [this, .. ByVendor.Values, plan] : ByVendor.Values.Prepend(this);

    public MediaLimits For(string model, bool onChatGptPlan = false)
    {
        if (onChatGptPlan && OnChatGptPlan is { } plan)
        {
            return plan;
        }

        var vendor = model.TrimStart('~').Split('/')[0];
        return ByVendor.FirstOrDefault(own => own.Key.Equals(vendor, StringComparison.OrdinalIgnoreCase)).Value ?? this;
    }
}