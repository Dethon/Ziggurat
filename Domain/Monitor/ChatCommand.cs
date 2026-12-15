namespace Domain.Monitor;

public enum ChatCommand
{
    Cancel,
    Clear,

    // Answered, unlike the other two: a turn the host answers with the conversation's summary
    // (ConversationGroup.Turn), queued behind whatever is running rather than dispatched at once.
    Compact
}

// The words a command is sent as, for whatever writes one out for a person or on their behalf.
public static class ChatCommandWords
{
    public const string Cancel = "/cancel";
    public const string Clear = "/clear";
    public const string Compact = "/compact";
}

public static class ChatCommandParser
{
    // The whole message, with the space a keyboard leaves around a word: a command followed by
    // anything else is a message.
    public static ChatCommand? Parse(string prompt)
    {
        return prompt.Trim().ToLowerInvariant() switch
        {
            ChatCommandWords.Clear => ChatCommand.Clear,
            ChatCommandWords.Cancel => ChatCommand.Cancel,
            ChatCommandWords.Compact => ChatCommand.Compact,
            _ => null
        };
    }
}