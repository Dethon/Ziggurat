using Domain.Apps;
using Domain.Tools;
using McpServerApps.Serving;
using Microsoft.AspNetCore.Http;

namespace McpServerApps.Checks;

// What `./check --refuse <kind>` answers every call of that kind the check's page makes: the envelope a
// household that does not answer is told with (transient_dependency), as a refusal a check lists (422),
// before anything is read, asked, written, told or counted. A check's household always answers, so what a
// page does when it does not was first seen on somebody's phone. The kinds are the errors file's own for a
// call that failed, since that is where what those pages met is read.
public static class CheckRefusals
{
    public static readonly IReadOnlyList<string> Kinds =
        [AppErrors.Kinds.Read, AppErrors.Kinds.Write, AppErrors.Kinds.Ask, AppErrors.Kinds.Notify, AppErrors.Kinds.Settings];

    public const string Flag = "--refuse";

    // The page shows it as a sentence, so it reads as the real one does, and says whose it is to whoever
    // reads the report.
    public static OriginAnswer Answer(string kind) => OriginAnswer.Envelope(StatusCodes.Status422UnprocessableEntity,
        ToolError.TransientDependency(
            $"The household could not be reached just now, so nothing was done (this check answers every {kind} so: {Flag} {kind}).",
            "Try again in a moment."));
}