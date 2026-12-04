namespace Domain.Exceptions;

// The accounts service answered, and vouches for nobody: the person's WebChat is off, and the channel
// asked about closes with it (WebChatOffAnswer). Neither an outage nor a stranger, so the channel tells
// them why and starts no turn.
public sealed class WebChatOffException()
    : Exception("The person's WebChat is off, so the accounts service vouches for them on no chat.");