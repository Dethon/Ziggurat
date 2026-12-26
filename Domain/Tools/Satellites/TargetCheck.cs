using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Domain.Contracts;
using Domain.DTOs.Voice;
using Domain.Exceptions;

namespace Domain.Tools.Satellites;

// What became of asking whether an announcement's target reaches a satellite.
public enum TargetReach
{
    Reached,
    NamesNothing,
    UnknownSatellites,
    ReachesNone,

    // The hub that would say could not be reached, answered with an error of its own, or refused the server's token.
    HubAway,
    HubFailed,
    TokenRefused
}

// Whether what a file announces to can be reached, asked of the voice hub before the file is kept: a target it cannot
// resolve is a timer or a watch that fires into silence, since by then the failure is only logged. The hub alone knows
// who is there and what a target means (ISatelliteCatalog); what its answer amounts to is said here once, for every
// mount that keeps a target. What to do about it is the mount's: a timer or a glucose watch may be left without a
// target to ring on the person's own channels, a home watch may not.
public sealed record TargetCheck
{
    private static readonly JsonSerializerOptions _json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private TargetCheck() { }

    public required TargetReach Reach { get; init; }

    // Which of the targets asked about it is, the first that is not reached.
    public int Index { get; init; }

    // The hub's satellites in words, null where the hub did not say.
    public string? Roster { get; init; }

    // What the reach is about: the ids nobody has, the target as written, the hub's status or its failure.
    private string? About { get; init; }

    // A target as a file writes it. One that does not read as a target names nothing.
    public static AnnounceTarget? Read(JsonObject target)
    {
        try
        {
            return target.Deserialize<AnnounceTarget>(_json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static string Describe(IReadOnlyList<SatelliteDescriptor> roster) => roster.Count == 0
        ? "none"
        : string.Join(", ", roster.Select(s => $"{s.Id} (room \"{s.Room}\")"));

    // The first of a file's targets that does not reach a satellite, or Reached. The roster is read once for all of
    // them. A target naming nothing is wrong whatever the hub says, so it is said even where the hub says nothing.
    public static async Task<TargetCheck> OfAsync(
        ISatelliteCatalog satellites, IReadOnlyList<AnnounceTarget?> targets, CancellationToken ct)
    {
        try
        {
            var roster = await satellites.GetAllAsync(ct);
            for (var index = 0; index < targets.Count; index++)
            {
                if (await UnreachedAsync(satellites, roster, targets[index], ct) is { } unreached)
                {
                    return unreached with { Index = index, Roster = Describe(roster) };
                }
            }

            return new TargetCheck { Reach = TargetReach.Reached };
        }
        catch (VoiceHubUnavailableException ex)
        {
            return NamingNothing(targets) ?? new TargetCheck { Reach = TargetReach.HubAway, About = ex.Message.TrimEnd('.') };
        }
        catch (VoiceHubRejectedException ex)
        {
            return NamingNothing(targets) ?? new TargetCheck
            {
                Reach = ex.TokenRefused ? TargetReach.TokenRefused : TargetReach.HubFailed,
                About = ex.StatusCode.ToString()
            };
        }
    }

    private static TargetCheck? NamingNothing(IReadOnlyList<AnnounceTarget?> targets) =>
        targets.Index().Where(t => NamesNothing(t.Item))
            .Select(t => new TargetCheck { Reach = TargetReach.NamesNothing, Index = t.Index })
            .FirstOrDefault();

    private static bool NamesNothing(AnnounceTarget? target) =>
        target is null or { SatelliteId: null, SatelliteIds: null or { Count: 0 }, Room: null, All: not true };

    private static async Task<TargetCheck?> UnreachedAsync(
        ISatelliteCatalog satellites, IReadOnlyList<SatelliteDescriptor> roster, AnnounceTarget? target, CancellationToken ct)
    {
        if (target is null || NamesNothing(target))
        {
            return new TargetCheck { Reach = TargetReach.NamesNothing };
        }

        // One id nobody has is refused though the others would ring: ringing only those hides the typo.
        IEnumerable<string> named = target.SatelliteIds is { Count: > 0 } ids
            ? ids.Where(id => id is not null)
            : target.SatelliteId is { } id ? [id] : [];
        var unknown = named.Except(roster.Select(s => s.Id), StringComparer.Ordinal).ToList();
        if (unknown.Count > 0)
        {
            return new TargetCheck { Reach = TargetReach.UnknownSatellites, About = string.Join(", ", unknown) };
        }

        return (await satellites.ResolveAsync(target, ct)).Count > 0
            ? null
            : new TargetCheck { Reach = TargetReach.ReachesNone, About = JsonSerializer.Serialize(target, _json) };
    }

    private string ErrorCode => Reach switch
    {
        TargetReach.NamesNothing => ToolError.Codes.InvalidArgument,
        TargetReach.UnknownSatellites or TargetReach.ReachesNone => ToolError.Codes.NotFound,
        TargetReach.TokenRefused => ToolError.Codes.Authentication,
        _ => ToolError.Codes.TransientDependency
    };

    // The refusal of the file, null where the target is reached: `field` is how the mount names the target, `undone`
    // what was not kept for it, and `advice` what the mount's caller can do about each reach.
    public ToolErrorResult? Refusal(string field, string undone, Func<TargetReach, string> advice)
    {
        if (Reach == TargetReach.Reached)
        {
            return null;
        }

        var known = Roster is null ? "" : $"Known satellites: {Roster}.";
        return Reach switch
        {
            TargetReach.NamesNothing => Refused(
                $"{field} must name satellites: {{satelliteId | satelliteIds | room | all}}.", $"{known} {advice(Reach)}".TrimStart()),
            TargetReach.UnknownSatellites => Refused($"{field} names unknown satellite(s): {About}. {known}", advice(Reach)),
            TargetReach.ReachesNone => Refused($"{field} {About} matches no satellite. {known}", advice(Reach)),
            TargetReach.HubAway => Refused(
                $"The voice hub is not answering ({About}), so {field} cannot be checked. {undone}", advice(Reach)),
            _ => Refused($"The voice hub answered {About}, so {field} cannot be checked. {undone}", advice(Reach))
        };

        ToolErrorResult Refused(string message, string hint) => ToolError.Result(ErrorCode, message, hint);
    }
}