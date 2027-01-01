using Domain.DTOs.Mail;

namespace Domain.Tools.Mail;

// One mailbox's folders as the paths under its folders/.
public sealed class MailTree
{
    private readonly ILookup<string?, IndexedFolder> _children;
    private readonly Dictionary<int, MailPlace> _places;

    public MailTree(IReadOnlyList<IndexedFolder> folders)
    {
        var known = folders.Select(folder => folder.ProviderId).ToHashSet(StringComparer.Ordinal);
        _children = folders
            .OrderBy(folder => folder.Role ?? (MailFolderRole)int.MaxValue)
            .ThenBy(folder => folder.Name, StringComparer.Ordinal)
            .ToLookup(folder => folder.ParentId is { } parent && known.Contains(parent) ? parent : null);
        Folders = [.. Under(null)];
        _places = Folders.ToDictionary(place => place.Folder.Id);
    }

    // Each before what is under it, the mailbox's own first.
    public IReadOnlyList<MailPlace> Folders { get; }

    public MailPlace? Deleted => Folders.FirstOrDefault(place => place.Folder.Role == MailFolderRole.Deleted);

    public MailPlace? At(int folder) => _places.GetValueOrDefault(folder);

    // Those directly in one, or at the top.
    public IEnumerable<MailPlace> In(MailPlace? parent) => _children[parent?.Folder.ProviderId].Select(folder => _places[folder.Id]);

    // The folder a path leads to, as far as its segments name one, and how many of them did.
    public (MailPlace? Place, int Named) Locate(IEnumerable<string> segments)
    {
        var (folder, named, _) = segments.Aggregate(
            (Folder: (IndexedFolder?)null, Named: 0, Ended: false),
            (at, segment) => !at.Ended && Find(at.Folder, segment) is { } next ? (next, at.Named + 1, false) : at with { Ended = true });
        return (folder is null ? null : _places[folder.Id], named);
    }

    // Spelled exactly, or as nothing else beside it is but for its case.
    private IndexedFolder? Find(IndexedFolder? parent, string segment)
    {
        var here = _children[parent?.ProviderId].ToList();
        return here.FirstOrDefault(folder => MailNames.FolderSegment(folder.Name) == segment)
               ?? (here.Where(folder => MailNames.FolderSegment(folder.Name).Equals(segment, StringComparison.OrdinalIgnoreCase))
                   .ToList() is [var only] ? only : null);
    }

    private IEnumerable<MailPlace> Under(MailPlace? parent) => _children[parent?.Folder.ProviderId].SelectMany(folder =>
    {
        var name = MailNames.FolderSegment(folder.Name);
        var place = new MailPlace(folder, parent is null ? name : $"{parent.Path}/{name}", parent);
        return Under(place).Prepend(place);
    });
}

// Path is under the mailbox's folders/, without a slash at either end. Parent is null at the top.
public sealed record MailPlace(IndexedFolder Folder, string Path, MailPlace? Parent)
{
    // This one, the one it is in, and so on up.
    public IEnumerable<MailPlace> Upwards => (Parent?.Upwards ?? []).Prepend(this);

    public bool IsWithin(MailFolderRole role) => Upwards.Any(place => place.Folder.Role == role);

    // Every message here is from the mailbox's own person.
    public bool HoldsOwn => Folder.Role is MailFolderRole.Sent or MailFolderRole.Drafts or MailFolderRole.Outbox;
}