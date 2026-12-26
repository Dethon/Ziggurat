using Domain.DTOs.Channel;
using Domain.DTOs.Household;
using Domain.DTOs.Sugary;
using Domain.Tools.Sugary.Vfs;

namespace Domain.Tools.Sugary.Watches;

// The household's people as one reader names them: everyone else Sugary is on for, under the folder
// /sugary/people shows them by (SugaryPath.FoldersOf), the reader under none.
public sealed class WatchedPeople(Account reader, IReadOnlyList<SugaryPerson> everyone)
{
    private readonly IReadOnlyList<(string Folder, SugaryPerson Person)> _others =
        SugaryPath.FoldersOf([.. everyone.Where(p => p.UsesSugary)], reader.UserId);

    public Account Reader => reader;

    // Whether an owner lets the reader see everyone's glucose.
    public bool Granted { get; } = everyone.Any(p => p.UserId == reader.UserId && p.ReadsEveryLog);

    // The reader's own name as a folder, which a trigger may name for the reader's own sensor.
    public string? OwnFolder { get; } = everyone.FirstOrDefault(p => p.UserId == reader.UserId) is { } self
        ? SugaryPath.FolderOf(self.DisplayName)
        : null;

    public IEnumerable<string> Folders => _others.Select(o => o.Folder);

    public bool Sees(StoredGlucoseWatch watch) =>
        watch.SubjectUserId == reader.UserId || watch.WriterUserId == reader.UserId || Granted;

    public string? Named(string folder) => _others.FirstOrDefault(o => o.Folder == folder).Person?.UserId;

    // How a trigger names this person to the reader: nothing for the reader, a folder for anyone
    // else, and their id for somebody the household no longer lists.
    public string? PersonOf(string userId) =>
        userId == reader.UserId ? null : _others.FirstOrDefault(o => o.Person.UserId == userId).Folder ?? userId;

    public string? NameOf(string userId) => everyone.FirstOrDefault(p => p.UserId == userId)?.DisplayName;
}