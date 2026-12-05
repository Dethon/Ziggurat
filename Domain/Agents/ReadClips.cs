using System.Globalization;
using Domain.DTOs.Channel;
using Microsoft.Extensions.AI;

namespace Domain.Agents;

// The clip of a video or recording the model read, or the PDF it read, as hydration leaves it inside the
// tool result that answered the read: an ordinary DataContent (video/mp4, audio/mpeg, application/pdf)
// carrying the line that labels it and how long it runs, or how many pages it has. The wire moves it out
// of the result (no provider takes a clip there, and Gemini drops a PDF there unseen) and the truncator
// weighs it by its running time or its pages, so both read those facts back from here.
public static class ReadClips
{
    private const string LabelKey = "ziggurat.readVideo.label";
    private const string SecondsKey = "ziggurat.readVideo.seconds";
    private const string PagesKey = "ziggurat.readDocument.pages";

    public static DataContent Clip(byte[] bytes, string mediaType, string label, double seconds) =>
        new(bytes, mediaType)
        {
            AdditionalProperties = new AdditionalPropertiesDictionary
            {
                [LabelKey] = label,
                [SecondsKey] = seconds
            }
        };

    // A PDF is sent under its own file name, which a provider shows the model beside it.
    public static DataContent Document(byte[] bytes, string fileName, string label, int pages) =>
        new(bytes, "application/pdf")
        {
            Name = fileName,
            AdditionalProperties = new AdditionalPropertiesDictionary
            {
                [LabelKey] = label,
                [PagesKey] = pages
            }
        };

    public static bool IsClip(AIContent content) =>
        content is DataContent { AdditionalProperties: { } properties } && properties.ContainsKey(LabelKey);

    public static bool IsRecording(DataContent clip) => AttachmentKinds.IsRecording(clip.MediaType);

    public static bool IsDocument(DataContent clip) => clip.MediaType == "application/pdf";

    // What the clip is called to the model: a recording is heard, a video watched, a document read.
    public static string NounOf(DataContent clip) =>
        IsDocument(clip) ? "document" : IsRecording(clip) ? "recording" : "video";

    public static string LabelOf(DataContent clip) =>
        clip.AdditionalProperties?.TryGetValue(LabelKey, out var label) == true ? label as string ?? "" : "";

    public static double? SecondsOf(DataContent clip) =>
        clip.AdditionalProperties?.TryGetValue(SecondsKey, out var seconds) == true ? seconds as double? : null;

    public static int? PagesOf(DataContent clip) =>
        clip.AdditionalProperties?.TryGetValue(PagesKey, out var pages) == true ? pages as int? : null;

    public static string Number(double value) => value.ToString("0.#", CultureInfo.InvariantCulture);
}