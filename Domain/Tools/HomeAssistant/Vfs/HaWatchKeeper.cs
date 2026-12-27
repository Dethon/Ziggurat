using System.Text.Json.Nodes;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.FileSystem;
using Domain.Exceptions;
using Domain.Prompts;
using Domain.Tools.Satellites;
using Domain.Tools.Watches;

namespace Domain.Tools.HomeAssistant.Vfs;

// The home as a keeper of watches: each is an automation of its own (HaWatches), and any caller may see and
// change any of them. Without a hub to ask (`satellites`), an announcement's target is written as it came.
public sealed class HaWatchKeeper(HaWatches watches, HaCatalogProvider catalogProvider, ISatelliteCatalog? satellites = null)
    : IWatchKeeper<HaWatchSpec, HaWatch>
{
    public string Skill => HomeWatchesSkill.Name;

    public string Original => "the automation";

    public HaWatchSpec Parse(string content)
    {
        var spec = HaWatchSpec.Parse(content);
        WatchSpec.CheckInsistent(spec.Effects.Select(e => (e as HaAnnounceEffect)?.Insistent));
        return spec;
    }

    // Read live from the home on every listing.
    public Task<FsResult<IReadOnlyList<string>>> ListAsync(FileSystemCaller caller, CancellationToken ct) =>
        AskAsync<IReadOnlyList<string>>(async () => [.. (await watches.ListAsync(ct)).Select(w => w.Id)]);

    public Task<FsResult<WatchFound<HaWatch>>> FindAsync(FileSystemCaller caller, string id, CancellationToken ct) =>
        AskAsync<WatchFound<HaWatch>>(async () => await watches.GetAsync(id, ct) is { } watch
            ? new WatchFound<HaWatch>.Kept(watch)
            : new WatchFound<HaWatch>.Free());

    // What the automation knows and the file does not. Its instants are said on the home's clock like every stamp
    // on the home's mount (HaDateTimeText.Stamp).
    public Task<FsResult<JsonObject>> StatusAsync(FileSystemCaller caller, HaWatch watch, CancellationToken ct) =>
        AskAsync(async () =>
        {
            var zone = (await catalogProvider.GetAsync(ct)).HomeZone;
            return new JsonObject
            {
                ["createdAt"] = HaDateTimeText.Stamp(watch.Meta.CreatedAt, zone),
                ["lastTriggeredAt"] = watch.State?.LastTriggered is { } triggered ? HaDateTimeText.Stamp(triggered, zone) : null,
                ["automationEntity"] = watch.State?.EntityId,
                ["enabled"] = watch.Enabled,
                ["spent"] = watch.Spent
            };
        });

    public async Task<FsResult<WatchWritten>> WriteAsync(
        FileSystemCaller caller, WatchWrite<HaWatchSpec, HaWatch> write, CancellationToken ct)
    {
        // The model is not told who is asking, and a fire attributed to nobody runs as the sender label the
        // callback stamps on it — memory read and written under a phantom user.
        var spec = write.Spec with { UserId = write.Spec.UserId ?? caller.Conversation?.UserId };
        if (await CheckTargetsAsync(spec, ct) is { } unreached)
        {
            return new FsResult<WatchWritten>.Err(unreached);
        }

        return await AskAsync(async () => new WatchWritten(PauseNote(
            spec, await watches.WriteAsync(write.Id, spec, write.AgentId, write.Replaces, caller.Delegation, ct))));
    }

    public Task<FsResult<WatchRemoved>> RemoveAsync(FileSystemCaller caller, HaWatch watch, CancellationToken ct) =>
        AskAsync(async () =>
        {
            await watches.DeleteAsync(watch.Id, ct);
            return new WatchRemoved("the automation was removed from the home");
        });

    // The on/off is a service call on the entity the reload produces, and a brand-new entity can
    // trail the write past the store's patience. The config was written and the home holds it
    // armed, so a watch asked for paused says so rather than reporting a pause that did not happen.
    private static string? PauseNote(HaWatchSpec spec, HaWatch written) =>
        !spec.Enabled && written.State is null
            ? "The watch was written, but the home had not loaded its automation entity in time to pause it, so it is armed. "
              + "Write it again with \"enabled\": false in a moment to pause it."
            : null;

    private async Task<ToolErrorResult?> CheckTargetsAsync(HaWatchSpec spec, CancellationToken ct)
    {
        var announces = spec.Effects.Index().Where(e => e.Item is HaAnnounceEffect).ToList();
        if (satellites is null || announces.Count == 0)
        {
            return null;
        }

        var check = await TargetCheck.OfAsync(
            satellites, [.. announces.Select(e => TargetCheck.Read(((HaAnnounceEffect)e.Item).Target))], ct);
        return check.Refusal($"effects[{announces[check.Index].Index}].target", "The watch was not written.", TargetAdvice);
    }

    private static string TargetAdvice(TargetReach reach) => reach switch
    {
        TargetReach.HubAway or TargetReach.HubFailed =>
            "Try again in a moment; a target the hub cannot vouch for would fire into silence.",
        TargetReach.TokenRefused =>
            "The Home Assistant server's announce token does not match the voice hub's; that is the deployment's to fix, not the file's.",
        _ => "Name one by its id or by the voice hub's own room name, never a Home Assistant area slug."
    };

    // The home's own refusal of a watch — a trigger it does not know, a key it requires — is told in its own words.
    private static async Task<FsResult<T>> AskAsync<T>(Func<Task<T>> ask) where T : class
    {
        try
        {
            return new FsResult<T>.Ok(await ask());
        }
        catch (HomeAssistantConfigRejectedException ex)
        {
            return FsError.Fail<T>(ToolError.Codes.InvalidArgument, $"Home Assistant rejected the watch: {ex.Message}",
                "The triggers, conditions and actions are Home Assistant's own JSON; fix the key it names and write the file again.");
        }
        catch (HomeAssistantNotFoundException ex)
        {
            return FsError.Fail<T>(ToolError.Codes.NotFound, ex.Message,
                "If every watch write answers 404, this home lacks the `config` integration (part of default_config), so watches are unavailable here.");
        }
        catch (HomeAssistantException ex)
        {
            return FsError.Fail<T>(ToolError.CodeFor(ex), ex.Message);
        }
    }
}