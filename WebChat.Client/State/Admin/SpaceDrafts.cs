using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Domain.Apps;
using Domain.DTOs.Admin;
using Domain.DTOs.Household;
using Domain.DTOs.WebChat;

namespace WebChat.Client.State.Admin;

// The spaces page's list between loading and saving: what the owner changed, and only that. Each space
// keeps the order it was loaded with — a move swaps two spaces' orders, an added space takes the next
// one — because the admin API merges two owners' saves space by space: the page used to number every
// space again by its place in the list, so removing one space changed the order of every space after
// it, and another owner removing a different space at the same time was refused for a change nobody made.
public sealed partial class SpaceDrafts
{
    private readonly List<SpaceDraft> _drafts;
    private readonly IReadOnlyList<HouseholdSpace> _loaded;

    public SpaceDrafts(IEnumerable<HouseholdSpace> loaded)
    {
        _drafts = [.. loaded.Select(SpaceDraft.Of)];
        _loaded = ToSection().Spaces;
    }

    public bool Changed => !ToSection().Spaces.SequenceEqual(_loaded);

    public IReadOnlyList<SpaceDraft> All => _drafts;

    public void Move(int index, int by)
    {
        var other = index + by;
        if (_drafts[index].Order == _drafts[other].Order)
        {
            // Two spaces sharing an order (two owners each added one at the end) cannot be told apart
            // by swapping, so the list is numbered by its places first.
            foreach (var (draft, place) in _drafts.Select((draft, place) => (draft, place)))
            {
                draft.Order = place;
            }
        }

        (_drafts[index].Order, _drafts[other].Order) = (_drafts[other].Order, _drafts[index].Order);
        (_drafts[index], _drafts[other]) = (_drafts[other], _drafts[index]);
    }

    public void Add(string slug, string name) => _drafts.Add(new SpaceDraft
    {
        Slug = slug.Trim(),
        Name = name.Trim(),
        AccentColor = SpaceConfig.DefaultAccentColor,
        Order = NextOrder
    });

    // Whether a space can be added at an address: written as one, and no other space's.
    public bool Takes(string slug) => SpaceConfig.IsValidSlug(slug.Trim()) && _drafts.All(draft => draft.Slug != slug.Trim());

    // The address offered for a name: its letters without their accents, and a hyphen for whatever is between words.
    public static string SlugFor(string name) =>
        BetweenWords().Replace(
            new string([.. name.Normalize(NormalizationForm.FormD).Where(c => !IsAccent(c))]).ToLowerInvariant(), "-").Trim('-');

    private static bool IsAccent(char c) => CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark;

    [GeneratedRegex("[^a-z0-9]+")]
    private static partial Regex BetweenWords();

    public void Remove(int index) => _drafts.RemoveAt(index);

    // A published app shared with the household as an app space: its name and colour (the admin API
    // stamps them again from the app), after the last space, at the app's own slug unless a space has it,
    // approving the reach the page showed of it.
    public void Share(AdminSpaceApp app) => _drafts.Add(new SpaceDraft
    {
        Slug = FreeSlug(app.Slug),
        Name = app.Name,
        AccentColor = app.AccentColor,
        AppId = app.Id,
        Order = NextOrder,
        Approved = app.Reach
    });

    // The household's published apps no space shares yet.
    public IReadOnlyList<AdminSpaceApp> Shareable(IEnumerable<AdminSpaceApp> apps) =>
        [.. apps.Where(app => _drafts.All(draft => draft.AppId != app.Id))];

    private int NextOrder => _drafts.Count == 0 ? 0 : _drafts.Max(d => d.Order) + 1;

    private string FreeSlug(string slug) =>
        Enumerable.Range(1, _drafts.Count + 1)
            .Select(n => n == 1 ? slug : $"{slug}-{n}")
            .First(candidate => _drafts.All(draft => draft.Slug != candidate));

    // What an app space's app asks beyond what this page would approve for it: what waits on an owner.
    public AppReach? PendingOf(SpaceDraft draft, AdminSpaces loaded) => loaded.PendingOf(draft.ToSpace());

    public SpacesSection ToSection() => new() { Spaces = [.. _drafts.Select(draft => draft.ToSpace())] };
}

public sealed class SpaceDraft
{
    public string Slug { get; init; } = "";

    // What the space is called as saved, so an article keeps its name while its field is edited;
    // none for a space added here and not saved yet.
    public string? SavedName { get; init; }

    public string Name { get; set; } = "";
    public string AccentColor { get; set; } = "";
    public string DefaultAgent { get; set; } = "";
    public int Order { get; set; }

    // The built app an app space shares, set when it is added; none for a chat space.
    public string? AppId { get; init; }

    // The reach approved for an app space's app, as loaded until the owner approves what it asks now; sent
    // back as loaded, since a save sending none would be merged as an owner taking the approval away.
    public AppReach? Approved { get; set; }

    public void Approve(AdminSpaceApp app) => Approved = app.Reach;

    public HouseholdSpace ToSpace() => new()
    {
        Slug = Slug,
        Name = Name.Trim(),
        AccentColor = AccentColor.Trim(),
        DefaultAgent = string.IsNullOrEmpty(DefaultAgent) || AppId is not null ? null : DefaultAgent,
        Order = Order,
        AppId = AppId,
        Approved = Approved
    };

    public static SpaceDraft Of(HouseholdSpace space) => new()
    {
        Slug = space.Slug,
        SavedName = space.Name,
        Name = space.Name,
        AccentColor = space.AccentColor,
        DefaultAgent = space.DefaultAgent ?? "",
        Order = space.Order,
        AppId = space.AppId,
        Approved = space.Approved
    };
}