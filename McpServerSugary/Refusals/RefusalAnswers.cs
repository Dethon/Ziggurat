using System.Text.Json;
using Microsoft.AspNetCore.Http;

namespace McpServerSugary.Refusals;

// The one shape a refusal has on the wire: a problem with its code beside the detail and each fact a field of its own.
public static class RefusalAnswers
{
    public static IResult Answer(this Refusal refusal, int status = StatusCodes.Status400BadRequest) =>
        Results.Problem(refusal.Detail, statusCode: status, extensions: refusal.Facts
            .Prepend(("code", refusal.Code.Word()))
            .Select(fact => new KeyValuePair<string, object?>(fact.Name, fact.Value)));

    public static string Word(this RefusalCode code) => JsonNamingPolicy.KebabCaseLower.ConvertName(code.ToString());
}