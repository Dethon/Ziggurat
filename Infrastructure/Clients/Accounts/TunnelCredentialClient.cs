using System.Net;
using Domain.DTOs.Tunnel;

namespace Infrastructure.Clients.Accounts;

// The accounts service's verdict on a tunnel's credential, asked by the relay on every open with the
// agent API's own credential (the service lists the agent as a caller by it, CALLERS__agent). A
// refusal is the service's 404 and its reason; anything else is an AccountsUnavailableException, so an
// outage is never mistaken for an unknown credential and a household's server is not told its
// credential is wrong when the deployment could not look.
public sealed class TunnelCredentialClient(HttpClient http, string credential)
{
    public const string ClientName = "accounts-tunnels";

    private readonly AccountsWire _accounts = new(http, credential);

    public async Task<TunnelVerdict> VerifyAsync(string tunnelCredential, string serverName, CancellationToken ct)
    {
        using var response = await _accounts.PostAsync(
            TunnelCredentialProtocol.VerifyPath, new TunnelCredentialQuery(tunnelCredential, serverName), ct);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            var refused = await AccountsWire.BodyAsync<TunnelCredentialRefused>(response, ct);
            return new TunnelVerdict.Refused(refused.Reason, refused.TenantId);
        }

        return new TunnelVerdict.Opens(await AccountsWire.ReadAsync<TunnelCredentialVerified>(response, ct));
    }

    // Who holds a server of that name, for the key commands; an outage throws, never an empty list,
    // since an empty one would let a retirement strand delegations nobody was asked for.
    public async Task<IReadOnlyList<TunnelServerHolder>> HoldersAsync(string serverName, CancellationToken ct)
    {
        using var response = await _accounts.PostAsync(
            TunnelCredentialProtocol.HoldersPath, new TunnelServerHoldersQuery(serverName), ct);
        return await AccountsWire.ReadAsync<IReadOnlyList<TunnelServerHolder>>(response, ct);
    }
}

public abstract record TunnelVerdict
{
    public sealed record Opens(TunnelCredentialVerified Credential) : TunnelVerdict;

    public sealed record Refused(TunnelCredentialRefusal Reason, string? TenantId = null) : TunnelVerdict;
}