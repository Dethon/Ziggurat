using Domain.Contracts;
using Domain.DTOs.Voice;

namespace Tests.Unit;

// The seam for every channel test: a Telegram or endpoint test fails for reasons about Telegram or
// the endpoint, never about whisper. What the adapter itself does against Lemonade is pinned once, at the HTTP boundary, in
// LemonadeTranscriptionClientTests.
internal sealed class FakeTranscriber : IAudioTranscriber
{
    private readonly List<TranscriptionRequest> _requests = [];

    public IReadOnlyList<TranscriptionRequest> Requests => _requests;
    public TranscriptionResult Result { get; set; } = new() { Text = "" };
    public Exception? Fails { get; set; }

    // Answers only once this has run, or gives up as a hung whisper does.
    public Task Answers { get; set; } = Task.CompletedTask;

    public async Task<TranscriptionResult> TranscribeAsync(TranscriptionRequest request, CancellationToken ct)
    {
        _requests.Add(request);
        await Answers.WaitAsync(TimeSpan.FromSeconds(5), ct);
        return Fails is null ? Result : throw Fails;
    }
}