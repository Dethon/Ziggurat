using System.Net.Http.Json;
using System.Text.Json;
using Domain.Exceptions;
using Domain.Security;

namespace Infrastructure.Clients.Accounts;

// A question put to the accounts service on the asker's own credential, for every client of it here, and the one
// judge of whether it could be asked. Whatever keeps an answer from being had — nobody reached, the HttpClient's
// own timeout, a failing status, a body that does not read — is an AccountsUnavailableException, so what a call
// over the network throws goes no further than this. A caller that hung up is told so instead, however the call
// ended: nobody is left to hear of an outage, and one must never be made of it. What a refusing status means is
// each client's to say, before it reads the answer.
internal sealed class AccountsWire(HttpClient http, string credential)
{
    // Whole when it returns: HttpClient reads the body first, so what is left to go wrong is reading it.
    public Task<HttpResponseMessage> PostAsync<T>(string path, T body, CancellationToken ct) =>
        JudgedAsync(async () =>
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, path.TrimStart('/')) { Content = JsonContent.Create(body) };
            request.Headers.TryAddWithoutValidation("Authorization", SharedSecret.Header(credential));
            return await http.SendAsync(request, ct);
        }, ct);

    public static async Task<T> ReadAsync<T>(HttpResponseMessage response, CancellationToken ct)
    {
        await HeardAsync(response, ct);
        return await BodyAsync<T>(response, ct);
    }

    // An answer that says nothing but that it was heard.
    public static Task HeardAsync(HttpResponseMessage response, CancellationToken ct) =>
        JudgedAsync(async () =>
        {
            await ThrowIfFailedAsync(response, ct);
            return true;
        }, ct);

    // What was answered under whatever status, for a client whose refusals say something. Never null.
    public static Task<T> BodyAsync<T>(HttpResponseMessage response, CancellationToken ct) =>
        JudgedAsync(async () => await response.Content.ReadFromJsonAsync<T>(JsonSerializerOptions.Web, ct)
                                ?? throw new JsonException("it answered null"), ct);

    // With what the service said of it, for whoever reads the log: a master key gone is no restart to wait out.
    private static async Task ThrowIfFailedAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (!response.IsSuccessStatusCode)
        {
            var said = await response.Content.ReadAsStringAsync(ct);
            throw new HttpRequestException(
                $"it answered {(int)response.StatusCode}{(said.Length == 0 ? "" : $", {said[..Math.Min(said.Length, 300)]}")}",
                null, response.StatusCode);
        }
    }

    private static async Task<T> JudgedAsync<T>(Func<Task<T>> call, CancellationToken ct)
    {
        try
        {
            return await call();
        }
        catch (Exception ex)
        {
            ct.ThrowIfCancellationRequested();
            throw new AccountsUnavailableException($"The accounts service could not be asked: {ex.Message}", ex);
        }
    }
}