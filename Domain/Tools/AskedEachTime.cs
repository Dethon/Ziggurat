using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.FileSystem;
using Microsoft.Extensions.AI;

namespace Domain.Tools;

// Whether a call is one its person is asked about every time: no whitelist, remembered yes or waived conversation lets
// it run, and a turn nobody started by hand asks too. For what cannot be taken back and is worth somebody's trouble to
// have an agent do: a message sent as the person, a rule that files their mail away. Read off the call's own arguments,
// and carried on the function as StartsLaterTurns is.
//
// `preview` says what such a call would do, for the person to read before they answer; none shows them the call as the
// model wrote it.
public sealed class AskedEachTime(
    Func<IReadOnlyDictionary<string, object?>, bool> asked, AskedEachTime.Previewing? preview = null)
{
    public delegate Task<FsResult<FsPreviewResult>> Previewing(
        IReadOnlyDictionary<string, object?> arguments, ConversationContext? caller, CancellationToken ct);

    public static readonly AskedEachTime Always = new(_ => true);

    // Where a call's own arguments carry what its person was shown and said yes to (FsPreviewResult.Agrees).
    public static readonly object AgreedKey = typeof(AskedEachTime);

    // A declaration that cannot read the arguments it was handed cannot say the call needs no asking.
    public bool About(IReadOnlyDictionary<string, object?> arguments)
    {
        try
        {
            return asked(arguments);
        }
        catch (Exception)
        {
            return true;
        }
    }

    public static bool Of(AIFunction tool, IReadOnlyDictionary<string, object?> arguments) =>
        tool.GetService<AskedEachTime>() is { } declaration && declaration.About(arguments);

    public static Task<FsResult<FsPreviewResult>> PreviewAsync(
        AIFunction tool, IReadOnlyDictionary<string, object?> arguments, ConversationContext? caller, CancellationToken ct) =>
        tool.GetService<AskedEachTime>()?.Preview is { } preview
            ? preview(arguments, caller, ct)
            : Task.FromResult(FsPreviewResult.AsWritten(""));

    public static string? AgreedIn(AIFunctionArguments? arguments) =>
        arguments?.Context?.TryGetValue(AgreedKey, out var agreed) == true ? agreed as string : null;

    public static AIFunction Carried(AIFunction tool, AskedEachTime declaration) =>
        new DeclaringFunction<AskedEachTime>(tool, declaration);

    private Previewing? Preview => preview;
}