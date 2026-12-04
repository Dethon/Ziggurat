using System.Net;

namespace Domain.DTOs.Channel;

// How the accounts service answers about a person whose WebChat an owner left off, on a channel that
// closes with it (Telegram, the chat's own): neither the person, whom the channel would vouch for, nor
// nobody (404), whom Telegram would ask for an invite, but a refusal of its own, so the channel tells
// them why and starts no turn. 403 alone is also a caller asking about a channel not its own, so the
// header is what tells them apart. Spelled once for the service, its session check and its client.
public static class WebChatOffAnswer
{
    public const HttpStatusCode Status = HttpStatusCode.Forbidden;
    public const string Header = "X-Ziggurat-Refusal";
    public const string Refusal = "no-webchat";
}