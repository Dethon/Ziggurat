namespace Domain.Contracts;

// A glob in progress. The matches arrive as they are found rather than as a finished collection,
// which is what lets a caller stop pulling once it has all it will report — on a tree whose root is
// a container root, that early exit is the difference between answering and enumerating everything.
// Matches arrive in enumeration order, not sorted: determinism was traded for the early exit, so a
// caller must not sort or assume a stable order. Cancellation propagates as the abort it is.
public sealed class GlobWalk
{
    // The walk hands itself to the sequence, so the counters below belong to the code doing the
    // walking. The sequence is lazy, so nothing reads them before the caller pulls.
    public GlobWalk(Func<GlobWalk, IAsyncEnumerable<string>> matches) => Matches = matches(this);

    public IAsyncEnumerable<string> Matches { get; }

    // What the walk cost, final once the sequence ends or is abandoned. A caller that stopped early
    // still reads how much of the tree its answer covers, which is the one thing a finished
    // collection could never tell it.
    public int EntriesScanned { get; private set; }

    public bool BudgetReached { get; private set; }

    // The links it met and neither followed nor matched, where it was asked for everything and saw all of it.
    public IReadOnlyList<string> Links { get; private set; } = [];

    // Only the walk itself reports, which is why the setters above are private rather than a
    // comment asking callers not to write them.
    public void Record(int entriesScanned, bool budgetReached)
    {
        EntriesScanned = entriesScanned;
        BudgetReached = budgetReached;
    }

    public void LeftOut(IReadOnlyList<string> links) => Links = links;
}