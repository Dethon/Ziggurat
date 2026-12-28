namespace Domain.Contracts;

// Another model, one that hears, asked to listen to a stretch of sound and write down what is in it: the
// words, who says them and every other sound. For a turn whose own model is not played it, because it does
// not hear or because what answers it takes no sound. What it wrote is text like any tool's answer, so the
// conversation keeps it as long as the rest, and no later request turns on the sound itself.
public interface ISoundListener
{
    // A line an event, each starting with its second of the file, which the MP3 starts at `fromSeconds` of.
    // Null where nothing could be written down: the model did not answer, or not in time. `question` is what the
    // turn's model wants to know of the sound, null for nothing: its answer follows the lines, after a blank one,
    // and counts any time in it from the start of the MP3.
    Task<string?> WriteDownAsync(byte[] mp3, double fromSeconds, string? question, CancellationToken ct);
}