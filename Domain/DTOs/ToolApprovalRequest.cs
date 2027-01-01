using System.Text.Json.Serialization;

namespace Domain.DTOs;

public record ToolApprovalRequest(
    string? MessageId,
    string ToolName,
    IReadOnlyDictionary<string, object?> Arguments)
{
    // Why the exec screen put this call to the person, as ExecScreenCodes, or null for a request
    // the screen had no part in. A channel renders the codes in its own language beside its
    // existing approval text; a request without them renders exactly as it always did.
    public IReadOnlyList<string>? Screen { get; init; }

    // What the call would do, by the mount it is made on, for a call asked about each time: shown in place of the
    // arguments, which are only what the model said of it.
    public CallPreview? Shows { get; init; }

    // Whether its asker waiving the conversation's approvals answers it, and so whether a channel offers to waive from
    // its question: never a call browsing a site logged in as them, nor one they are asked about each time.
    [JsonIgnore]
    public bool IsWaivable => !Says(ExecScreenCodes.AsPerson) && IsRememberable;

    // Whether a yes may be remembered for the next such call, and so whether a channel offers to.
    [JsonIgnore]
    public bool IsRememberable => !Says(ExecScreenCodes.EachTime);

    private bool Says(string code) => Screen?.Contains(code) == true;
}