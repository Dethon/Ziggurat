namespace WebChat.Client.Components.Chat;

// Going on from one of a reply's own calls (ContinueFromCall), as its steps offer it: whether a call, by its id, is asked
// about first (MessageActionsLogic.AsksBeforeGoingOnFrom), and what choosing one does. A reply that may not be gone on
// from has none, and neither has a worker's step: its calls are no part of the conversation.
public sealed record CallContinuation(Func<string, bool> AsksFirst, Action<string> Choose);

// The version of a slot a person chose, by its place among them.
public sealed record VersionChoice(string Slot, int Index);