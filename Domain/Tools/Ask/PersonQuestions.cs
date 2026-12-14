namespace Domain.Tools.Ask;

// Where a call's question for the turn's person goes: the approval client puts it on each call's
// own arguments, as it does the turn's permissions, so the tool asks whoever that very turn acts
// for and nothing is read off the invocation in flight. Null is nobody answered.
public sealed class PersonQuestions(Func<string, IReadOnlyList<string>, CancellationToken, Task<string?>> ask)
{
    public static readonly object ContextKey = typeof(PersonQuestions);

    // Nobody to ask: a call with no approval client behind it, a fire nobody is present for, and a
    // turn that asks nobody.
    public static readonly PersonQuestions Nobody = new((_, _, _) => Task.FromResult<string?>(null));

    public Task<string?> AskAsync(string question, IReadOnlyList<string> choices, CancellationToken ct) =>
        ask(question, choices, ct);
}