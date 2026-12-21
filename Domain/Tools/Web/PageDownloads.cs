using System.Text.Json.Nodes;
using Domain.Contracts;

namespace Domain.Tools.Web;

// How the files a page handed over read in an envelope: where each was kept, or why it was not.
public static class PageDownloads
{
    public static JsonArray? ToJson(IReadOnlyList<PageDownload> downloads) =>
        downloads.Count == 0 ? null : new JsonArray([.. downloads.Select(ToJson)]);

    // A null is left out rather than written: a kept file has no reason, one not kept no path.
    private static JsonNode ToJson(PageDownload download) => new JsonObject(
        new (string Key, JsonNode? Value)[]
            {
                ("filename", download.Filename),
                ("url", download.Url),
                ("path", download.Path),
                ("bytes", download.Bytes),
                ("notKept", download.NotKept)
            }
            .Where(field => field.Value is not null)
            .Select(field => KeyValuePair.Create(field.Key, field.Value)));
}