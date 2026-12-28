using Domain.Contracts;

namespace Tests.Unit.Domain.Tools.FileSystem;

internal sealed class FakeSoundListener : ISoundListener
{
    public string? Answer { get; set; }

    public (byte[] Mp3, double From, string? Question)? Asked { get; private set; }

    public Task<string?> WriteDownAsync(byte[] mp3, double fromSeconds, string? question, CancellationToken ct)
    {
        Asked = (mp3, fromSeconds, question);
        return Task.FromResult(Answer);
    }
}