using Microsoft.Extensions.AI;

namespace Domain.Tools;

// Whether a call is one its person is asked about every time: no whitelist, remembered yes or waived conversation lets
// it run, and a turn nobody started by hand asks too. For what cannot be taken back and is worth somebody's trouble to
// have an agent do: a message sent as the person, a rule that files their mail away. Read off the call's own arguments,
// and carried on the function as StartsLaterTurns is.
public sealed class AskedEachTime(Func<IReadOnlyDictionary<string, object?>, bool> asked)
{
    public static readonly AskedEachTime Always = new(_ => true);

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

    public static AIFunction Carried(AIFunction tool, AskedEachTime declaration) =>
        new DeclaringFunction<AskedEachTime>(tool, declaration);
}