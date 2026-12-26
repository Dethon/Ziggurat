using Domain.DTOs;
using Domain.Prompts;
using Domain.Tools.Watches;

namespace Domain.Tools.Sugary.Watches;

// The household's glucose watches, at /watchers beside the home's: a watch whose triggers are glucose
// kinds is Sugary's.
public sealed class SugaryWatchFileSystem(SugaryWatchKeeper keeper) : WatchFileSystem<GlucoseWatchSpec, SeenGlucoseWatch>(keeper)
{
    public const string Name = "sugary-watches";

    public override string FilesystemName => Name;

    public override FileSystemUnion? Union => new(Watchers.RouteBy, [.. GlucoseTrigger.Kinds]);

    public override string DescribeMount =>
        "Glucose watches: standing instructions Sugary runs when someone's glucose crosses a level, changes fast, "
        + "is forecast to cross one, or their sensor stops, fails to link or is ending — each "
        + "`/watchers/<id>/watch.json` (create, edit, delete) with a read-only `status.json` beside it, in mg/dL. "
        + "A watch whose triggers are glucose, glucose_trend, glucose_forecast or sensor is one of these, "
        + "shown to the person it watches, its writer and whoever may read everyone's log. Load the "
        + $"`{GlucoseWatchesSkill.Name}` skill first.";

    public override string DescribeRead =>
        "Reads a watch: /watchers/<id>/watch.json is the watch as written, status.json beside it when it was "
        + "created and last fired, whether it is spent, whose sensor it watches and whether each trigger holds now.";

    public override string DescribeDelete => "Removes a watch: fs_delete /watchers/<id> (or its watch.json).";
}