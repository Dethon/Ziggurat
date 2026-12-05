using System.Globalization;
using Microsoft.Extensions.AI;

namespace Domain.Agents;

// The clip of a video the model read, as hydration leaves it inside the tool result that answered the
// read: an ordinary video DataContent carrying the line that labels it and how long it runs. The wire
// moves it out of the result (no provider takes a video there) and the truncator weighs it by its
// running time, so both read those two facts back from here.
public static class ReadVideoClips
{
    private const string LabelKey = "ziggurat.readVideo.label";
    private const string SecondsKey = "ziggurat.readVideo.seconds";

    public static DataContent Clip(byte[] bytes, string label, double seconds) =>
        new(bytes, "video/mp4")
        {
            AdditionalProperties = new AdditionalPropertiesDictionary
            {
                [LabelKey] = label,
                [SecondsKey] = seconds
            }
        };

    public static bool IsClip(AIContent content) =>
        content is DataContent { AdditionalProperties: { } properties } && properties.ContainsKey(LabelKey);

    public static string LabelOf(DataContent clip) =>
        clip.AdditionalProperties?.TryGetValue(LabelKey, out var label) == true ? label as string ?? "" : "";

    public static double? SecondsOf(DataContent clip) =>
        clip.AdditionalProperties?.TryGetValue(SecondsKey, out var seconds) == true ? seconds as double? : null;

    public static string Number(double value) => value.ToString("0.#", CultureInfo.InvariantCulture);
}