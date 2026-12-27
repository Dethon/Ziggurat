using Domain.DTOs.Metrics;
using Domain.DTOs.Metrics.Enums;

namespace Dashboard.Client.Metrics;

// The voice figures more than one page shows, so each reads the same wherever it stands.
public static class VoiceFigures
{
    // How long a person waits for an answer. Never WakeToFirstAudioMs, which starts at mic-open: its median grows
    // with however long they spoke. That one stays in the Voice page's metric selector.
    public static double MedianWaitMs(IEnumerable<VoiceEvent> events)
    {
        var waits = events
            .Where(e => e.Metric == VoiceMetric.SpeechEndToFirstAudioMs && e.DurationMs is not null)
            .Select(e => e.DurationMs!.Value)
            .Order()
            .ToList();
        return waits.Count > 0 ? waits[waits.Count / 2] : 0;
    }
}