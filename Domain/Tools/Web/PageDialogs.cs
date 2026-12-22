using System.Text.Json.Nodes;
using Domain.Contracts;

namespace Domain.Tools.Web;

// How a page's dialogs read in an envelope: what it asked or said, and the answer it got.
public static class PageDialogs
{
    public static bool IsACancelledQuestion(PageDialog dialog) =>
        dialog is { Accepted: false, Type: "confirm" or "prompt" };

    public static JsonArray? ToJson(IReadOnlyList<PageDialog> dialogs) =>
        dialogs.Count == 0
            ? null
            : new JsonArray([.. dialogs.Select(d => (JsonNode)new JsonObject
            {
                ["type"] = d.Type,
                ["message"] = d.Message,
                ["answer"] = d switch
                {
                    { Type: "alert" } => "acknowledged",
                    { Accepted: true } => "accepted",
                    _ => "cancelled"
                }
            })]);
}