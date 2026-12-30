namespace WebChat.Client.Components.Admin;

// What the features page says the features with a catch do: Sugary's log is each person's, a timer
// rings only where the household runs a voice server, and apps are the operator's to turn on.
public static class FeatureHints
{
    public const string Timers =
        "Agents start timers that ring on the household's voice satellites, or arrive as a message where there are none.";

    public const string Sugary =
        "Agents read and write each person's own log of meals and doses. The pantry and recipes are the household's.";

    public const string Apps =
        "Agents build small web apps for the household. Only the deployment's operator turns it on or off.";
}