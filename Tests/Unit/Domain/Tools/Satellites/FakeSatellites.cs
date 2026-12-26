using Domain.Contracts;
using Domain.DTOs.Voice;
using Domain.Exceptions;

namespace Tests.Unit.Domain.Tools.Satellites;

// A voice hub's satellites as the mounts ask for them, resolving a target as the hub does (satelliteIds, then
// satelliteId, then room, then all). One that is away or refuses throws what the HTTP adapter throws.
internal sealed class FakeSatellites(params SatelliteDescriptor[] roster) : ISatelliteCatalog
{
    private Exception? _failure;

    public static FakeSatellites Away() => new() { _failure = new VoiceHubUnavailableException("connection refused") };

    public static FakeSatellites Answering(int status) =>
        new() { _failure = new VoiceHubRejectedException(status, $"The voice hub answered {status}.") };

    public int RosterReads { get; private set; }

    public int Calls { get; private set; }

    public async Task<IReadOnlyList<SatelliteDescriptor>> GetAllAsync(CancellationToken ct)
    {
        RosterReads++;
        await AnswerAsync();
        return roster;
    }

    public async Task<IReadOnlyList<string>> ResolveAsync(AnnounceTarget target, CancellationToken ct)
    {
        await AnswerAsync();
        return roster.Where(s => target switch
        {
            { SatelliteIds: { Count: > 0 } ids } => ids.Contains(s.Id),
            { SatelliteId: { } id } => s.Id == id,
            { Room: { } room } => s.Room.Equals(room, StringComparison.OrdinalIgnoreCase),
            _ => target.All == true
        }).Select(s => s.Id).ToList();
    }

    // Yields first, so a caller that forgets to await the hub is caught by the tests.
    private async Task AnswerAsync()
    {
        Calls++;
        await Task.Yield();
        if (_failure is not null)
        {
            throw _failure;
        }
    }
}