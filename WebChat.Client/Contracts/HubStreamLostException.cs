namespace WebChat.Client.Contracts;

// A hub stream's wire went not live while it was being read: what its reader read stands, the stream
// itself did not fail, and whatever it carried may still be going on at the hub. Its own ending, so a
// reader cannot take it for the stream finishing (the reply is not over) nor for the stream failing
// (nothing is said to the person).
public sealed class HubStreamLostException(Exception transportFault)
    : Exception("The connection was lost while the stream was being read.", transportFault);