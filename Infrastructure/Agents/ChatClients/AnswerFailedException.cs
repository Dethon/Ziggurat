namespace Infrastructure.Agents.ChatClients;

// A provider that said in its answer's stream, under a 200, that it could not answer, in its own words. A
// failed request like any other to whoever asked.
public sealed class AnswerFailedException(string message) : HttpRequestException(message);