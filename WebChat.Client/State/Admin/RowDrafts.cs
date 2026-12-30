namespace WebChat.Client.State.Admin;

// The fields of a page whose rows are saved one at a time: each as the admin API last answered it, until the owner
// edits them. A row's save is answered with every row, so an edit waiting in another one is kept for its own save;
// a row whose saved values did change shows those, whoever changed them.
public sealed class RowDrafts<TRow, TDraft>(Func<TRow, string> idOf, Func<TRow, TDraft> draftOf)
    where TDraft : class, IEquatable<TDraft>
{
    private Dictionary<string, (TDraft Saved, TDraft Shown)> _drafts = [];

    public TDraft For(TRow row) =>
        (_drafts.TryGetValue(idOf(row), out var draft) ? draft : _drafts[idOf(row)] = Fresh(row)).Shown;

    public bool Changed(TRow row) => !For(row).Equals(draftOf(row));

    public void Reset(IEnumerable<TRow> rows) => _drafts = rows.ToDictionary(idOf, row =>
        _drafts.TryGetValue(idOf(row), out var draft) && draft.Saved.Equals(draftOf(row)) ? draft : Fresh(row));

    // Back to what is saved: the row is drawn from what was last answered when it is next asked for.
    public void Forget(string id) => _drafts.Remove(id);

    // Two of them: the one shown is edited in place.
    private (TDraft, TDraft) Fresh(TRow row) => (draftOf(row), draftOf(row));
}