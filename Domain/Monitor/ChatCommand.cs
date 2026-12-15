namespace Domain.Monitor;

public enum ChatCommand
{
    Cancel,
    Clear,

    // Answered, unlike the other two: a turn the host answers with the conversation's summary
    // (ConversationGroup.Turn), queued behind whatever is running rather than dispatched at once.
    Compact
}

public static class ChatCommandParser
{
    public static ChatCommand? Parse(string prompt)
    {
        return prompt.ToLowerInvariant() switch
        {
            "/clear" => ChatCommand.Clear,
            "/cancel" => ChatCommand.Cancel,
            "/compact" => ChatCommand.Compact,
            _ => null
        };
    }
}