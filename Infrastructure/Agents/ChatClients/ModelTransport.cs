namespace Infrastructure.Agents.ChatClients;

// What an agent's OpenRouter requests go out through in place of the shared pool, for a host that keeps what its
// models are sent, as the behavioural eval does. No deployment registers one.
public sealed record ModelTransport(HttpMessageHandler Handler);