using System.Text.Json.Nodes;
using Domain.Contracts;
using Domain.DTOs.Channel;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Domain.Tools.HomeAssistant.Vfs;

// The watches as the home holds them. Nothing is stored here: every read lists the automations and
// projects the prefixed ones back into files, every write renders the file into an automation and
// hands it to the home. Func<IHomeAssistantClient>, as the catalog provider takes it, so the
// transient client is not pinned by a singleton.
public sealed class HaWatches(Func<IHomeAssistantClient> clientFactory, TimeProvider? timeProvider = null, ILogger? logger = null)
{
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private readonly ILogger _logger = logger ?? NullLogger.Instance;

    // One states fetch plus one config read per watch, on every root glob and every prompt serve:
    // the mount's first live call per turn. Cheap at a handful of watches; a short cache is the
    // answer if that count grows, not a cap on the reads.
    public async Task<IReadOnlyList<HaWatch>> ListAsync(CancellationToken ct)
    {
        var client = clientFactory();
        var states = (await client.ListAutomationsAsync(ct))
            .Where(a => HaWatchAutomation.IsWatch(a.ConfigId))
            .ToList();
        var configs = await Task.WhenAll(states.Select(s => client.GetAutomationConfigAsync(s.ConfigId!, ct)));

        return states.Zip(configs)
            .Select(pair => Projected(pair.First.ConfigId!, pair.Second, pair.First))
            .OfType<HaWatch>()
            .OrderBy(w => w.Id, StringComparer.Ordinal)
            .ToList();
    }

    // A prefixed automation the subtree cannot read stays the operator's and is left alone — but
    // the prefix is ours, so its absence is said once per listing by id rather than silently: the
    // automation keeps running in the home, and "my watch disappeared" needs somewhere to start.
    private HaWatch? Projected(string automationId, JsonObject? config, HaAutomationState? state)
    {
        if (config is null)
        {
            return null;
        }

        var watch = HaWatchAutomation.Project(automationId, config, state);
        if (watch is null)
        {
            _logger.LogWarning(
                "Automation {AutomationId} carries the watch prefix but its description is not watch metadata; it is not listed under /watchers and still runs in the home",
                automationId);
        }
        return watch;
    }

    public async Task<HaWatch?> GetAsync(string watchId, CancellationToken ct)
    {
        var client = clientFactory();
        var id = HaWatchAutomation.AutomationId(watchId);
        var config = await client.GetAutomationConfigAsync(id, ct);
        if (config is null)
        {
            return null;
        }

        var state = (await client.ListAutomationsAsync(ct)).FirstOrDefault(a => a.ConfigId == id);
        return Projected(id, config, state);
    }

    // Create or replace, under the same id, so a change never leaves a second watch. The creator
    // and the creation instant survive a replacement: the agent that created a watch is the one
    // that runs its prompts, whoever edits it later. The delegation does not: it is the write's,
    // and a write that carried none leaves the watch acting for nobody. Nor does where it was written:
    // its fires work in the workspace of the conversation that last wrote it.
    public async Task<HaWatch> WriteAsync(
        string watchId, HaWatchSpec spec, string agentId, HaWatch? existing, string? delegation,
        ConversationRef? writtenIn, CancellationToken ct)
    {
        var client = clientFactory();
        var meta = new HaWatchMetadata(
            existing?.Meta.AgentId ?? agentId,
            spec.Effects,
            spec.Once,
            spec.DeliverTo,
            spec.UserId,
            existing?.Meta.CreatedAt ?? _time.GetUtcNow(),
            spec.Enabled,
            delegation,
            writtenIn);
        var id = HaWatchAutomation.AutomationId(watchId);

        await client.UpsertAutomationConfigAsync(id, HaWatchAutomation.Render(watchId, spec, meta), ct);

        // The config write reloads the automation, and its on/off state is the entity's, not the
        // config's: a pause or a resume is a service call on the entity the reload produced. A
        // brand-new entity can trail the write by a moment, so it is asked for a few times before a
        // watch created paused would be left on.
        var state = await ReloadedStateAsync(client, id, ct);
        if (state is not null && state.IsOn != spec.Enabled)
        {
            await client.CallServiceAsync("automation", spec.Enabled ? "turn_on" : "turn_off", state.EntityId, null, ct);
            state = state with { IsOn = spec.Enabled };
        }

        return new HaWatch(watchId, spec with { Enabled = state?.IsOn ?? spec.Enabled }, meta, state);
    }

    // The same automation with another delegation in its metadata, and nothing else touched: the
    // entity's on/off is left where the home has it, so a spent one-shot is not re-armed by the
    // operator re-signing its delegation.
    public Task ReplaceDelegationAsync(HaWatch watch, string delegation, CancellationToken ct) =>
        clientFactory().UpsertAutomationConfigAsync(
            HaWatchAutomation.AutomationId(watch.Id),
            HaWatchAutomation.Render(watch.Id, watch.Spec, watch.Meta with { Delegation = delegation }),
            ct);

    private async Task<HaAutomationState?> ReloadedStateAsync(IHomeAssistantClient client, string id, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            var state = (await client.ListAutomationsAsync(ct)).FirstOrDefault(a => a.ConfigId == id);
            if (state is not null || attempt == 4)
            {
                return state;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(200), _time, ct);
        }
    }

    public Task DeleteAsync(string watchId, CancellationToken ct) =>
        clientFactory().DeleteAutomationConfigAsync(HaWatchAutomation.AutomationId(watchId), ct);

    // The read-only status beside the file: what the automation knows and the file does not. Its
    // instants are said on the home's clock like every stamp on the mount (HaDateTimeText.Stamp).
    public static string RenderStatus(HaWatch watch, TimeZoneInfo? homeZone = null) => new JsonObject
    {
        ["createdAt"] = HaDateTimeText.Stamp(watch.Meta.CreatedAt, homeZone),
        ["lastTriggeredAt"] = watch.State?.LastTriggered is { } triggered ? HaDateTimeText.Stamp(triggered, homeZone) : null,
        ["automationEntity"] = watch.State?.EntityId,
        ["enabled"] = watch.Enabled,
        ["spent"] = watch.Spent
    }.ToJsonString(_indented);

    private static readonly System.Text.Json.JsonSerializerOptions _indented = new() { WriteIndented = true };
}