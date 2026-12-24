using Microsoft.Extensions.AI;

namespace Domain.DTOs;

// An answer of the model's that failed without ending its turn: it was asked for again, or the call it had
// made was run all the same. An error content like the one a turn ends on, told apart by the call it came
// after, which is where a page draws it (ToolCallStep.ErrorsAfter). It stays in the conversation, for its
// reader alone: no model is sent an error.
public static class TemporaryError
{
    private const string CallKey = "AfterCallId";

    public static ErrorContent After(string callId, ErrorContent error) => new(error.Message)
    {
        ErrorCode = error.ErrorCode,
        AdditionalProperties = new AdditionalPropertiesDictionary { [CallKey] = callId }
    };

    // Null for the error a turn ended on.
    public static string? CallOf(ErrorContent error) => error.AdditionalProperties?.GetValueOrDefault(CallKey) as string;
}