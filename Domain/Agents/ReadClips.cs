using System.Globalization;
using Microsoft.Extensions.AI;

namespace Domain.Agents;

// The clip of a video or recording the model read, as hydration leaves it inside the tool result that
// answered the read: an ordinary DataContent (video/mp4, audio/mpeg) carrying the line that labels it and
// how long it runs. The wire moves it out of the result (no provider takes either there) and the
// truncator weighs it by its running time, so both read those two facts back from here.
public static class ReadClips
{
    private const string LabelKey = "ziggurat.readVideo.label";
    private const string SecondsKey = "ziggurat.readVideo.seconds";

    public static DataContent Clip(byte[] bytes, string mediaType, string label, double seconds) =>
        new(bytes, mediaType)
        {
            AdditionalProperties = new AdditionalPropertiesDictionary
            {
                [LabelKey] = label,
                [SecondsKey] = seconds
            }
        };

    public static bool IsClip(AIContent content) =>
        content is DataContent { AdditionalProperties: { } properties } && properties.ContainsKey(LabelKey);

    public static bool IsRecording(DataContent clip) =>
        clip.MediaType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase);

    // What the clip is called to the model: a recording is heard, a video watched.
    public static string NounOf(DataContent clip) => IsRecording(clip) ? "recording" : "video";

    public static string LabelOf(DataContent clip) =>
        clip.AdditionalProperties?.TryGetValue(LabelKey, out var label) == true ? label as string ?? "" : "";

    public static double? SecondsOf(DataContent clip) =>
        clip.AdditionalProperties?.TryGetValue(SecondsKey, out var seconds) == true ? seconds as double? : null;

    public static string Number(double value) => value.ToString("0.#", CultureInfo.InvariantCulture);
}
