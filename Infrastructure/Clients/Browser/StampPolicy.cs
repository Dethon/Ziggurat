namespace Infrastructure.Clients.Browser;

// What an intent's work may stamp, and whether as a restamp or an additive pass: one value, so the lease's
// supersede flag and the capture's augment choice cannot come apart.
public abstract record StampPolicy
{
    public static readonly StampPolicy None = new NoStamp();

    public static StampPolicy Restamp(RefNamespace ns) => new Restamping(ns);

    public static StampPolicy AugmentUnlessNavigated(RefNamespace ns) => new Augmenting(ns);

    internal sealed record NoStamp : StampPolicy;

    internal sealed record Restamping(RefNamespace Ns) : StampPolicy;

    internal sealed record Augmenting(RefNamespace Ns) : StampPolicy;

    internal RefNamespace? Namespace => this switch
    {
        Restamping r => r.Ns,
        Augmenting a => a.Ns,
        _ => null
    };
}