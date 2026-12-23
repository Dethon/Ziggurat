using Domain.Contracts;

namespace Tests.Unit.Domain.Tools.FileSystem;

internal sealed class FakeSoundListener : ISoundListener
{
    public string? Answer { get; set; }

    public (byte[] Mp3, double From)? Asked { get; private set; }

    public Task<string?> WriteDownAsync(byte[] mp3, double fromSeconds, CancellationToken ct)
    {
        Asked = (mp3, fromSeconds);
        return Task.FromResult(Answer);
    }
}