using Domain.Tools;
using McpServerApps.Checks;
using McpServerApps.Serving;
using McpServerApps.Store;
using Microsoft.AspNetCore.Http;

namespace McpServerApps.Calls;

// A kind of call a page makes of its own origin, as the calls it is made by: a read is one for each operation, an ask
// one alone. Registered, its calls are taken (PageCalls).
public interface IPageCallKind
{
    internal IReadOnlyList<PageCall> Calls { get; }
}

// One call a page may make, as its own work and what sets it apart from every other. What is not said here is the same
// for them all and is PageCalls'.
internal sealed record PageCall
{
    public required string Path { get; init; }

    // What `--refuse` calls it (CheckRefusals), none where no check refuses it.
    public required string? Kind { get; init; }

    // The most its body may be, and what it says (PageRequest.Said), null where that is not its shape: none where the
    // call reads its body itself. One larger, never held, and one of another shape are Malformed alike.
    public required int MaxBytes { get; init; }
    public Func<byte[], object?>? Shape { get; init; }
    public required OriginAnswer Malformed { get; init; }

    // The same of a form, for one that takes it in its body's place.
    public (long MaxBytes, OriginAnswer Malformed)? Form { get; init; }

    // While who is asking could not be checked, and while whether the app is shared with them could not.
    public required (OriginAnswer Viewer, OriginAnswer Access) Unchecked { get; init; }

    // Unchecked, where the page is told both in the same words.
    public static (OriginAnswer Viewer, OriginAnswer Access) Alike(string nothing, string again)
    {
        var told = OriginAnswer.Envelope(StatusCodes.Status503ServiceUnavailable, ToolError.TransientDependency(
            $"Who is asking, or whether this app is shared with them, could not be checked just now, so {nothing}.", again));
        return (told, told);
    }

    // Why this origin carries out none now, whatever it says: judged before one is counted or read.
    public Func<Admission.Open, OriginAnswer?>? Withheld { get; init; }

    // How often a session may make it, shared by the calls that spend it together: none where it is not counted.
    public SessionMinutes? Rate { get; init; }

    public required Func<PageRequest, CancellationToken, Task<OriginAnswer>> Answer { get; init; }

    // A check's, answered from its viewport and done nowhere: none where a check's is carried out as any other, by
    // what tells it from its proof.
    public Func<PageRequest, CheckRecord.Viewport, OriginAnswer>? Mocked { get; init; }

    // A check's, answered so before anything of it is looked at, counted or kept.
    public OriginAnswer? Unheard { get; init; }

    // What a check's report lists of one, as it was asked and answered (its own records). One failed that it lists
    // nothing for (null) is a failed request there, as the browser saw it.
    public Func<PageRequest, OriginAnswer, IReadOnlyList<object>?>? Listed { get; init; }

    // Whether an assertion's `apps.writes()` waits for one being answered: what it reads is what these did.
    public bool Awaited { get; init; }

    // Whether what it answers once admitted is its status alone, without the headers every other's carries.
    public bool Bare { get; init; }
}

// One call as it is carried out: who makes it and of which app, all settled, and what it says, within its bounds.
// Check is the viewport a check's arrived in, none for a viewer's.
internal sealed record PageRequest(HttpRequest Http, Admission.Open Opened, CheckRecord.Viewport? Check)
{
    public AppSession Session => Opened.Session;
    public BuiltApp App => Opened.App;
    public ServedFiles Served => Opened.Served;

    // Empty where the body went unread: a form's, or one over its bound.
    public byte[] Body { get; init; } = [];
    public IFormCollection? Form { get; init; }

    // What the body says in its call's shape. None only where a check lists one that was Malformed.
    public object? Said { get; init; }
}