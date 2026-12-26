using Domain.DTOs;
using Domain.Prompts;
using Domain.Tools.Watches;

namespace Domain.Tools.HomeAssistant.Vfs;

// The home's watches, at /watchers.
public sealed class HaWatchFileSystem(HaWatchKeeper keeper) : WatchFileSystem<HaWatchSpec, HaWatch>(keeper)
{
    public const string Name = "ha-watches";

    public override string FilesystemName => Name;

    // Every trigger Home Assistant knows is this member's: it claims no value and takes whatever no
    // other member claims.
    public override FileSystemUnion? Union => new(Watchers.RouteBy, [], Fallback: true);

    public override string DescribeMount =>
        "The home's watches: standing instructions the home runs when an entity meets a condition, "
        + "each a Home Assistant automation written as `/watchers/<id>/watch.json` (create, edit, "
        + $"delete), with a read-only `status.json` beside it. Load the `{HomeWatchesSkill.Name}` skill first; a watch on "
        + "a person's glucose is Sugary's where Sugary serves glucose watches here too.";

    public override string DescribeRead =>
        "Reads a watch: /watchers/<id>/watch.json is the watch as written, status.json beside it its "
        + "createdAt/lastTriggeredAt/spent.";

    public override string DescribeDelete =>
        "Removes a watch: fs_delete /watchers/<id> (or its watch.json) deletes the automation from "
        + "the home.";
}