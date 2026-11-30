using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;

namespace Tests.Integration.Fixtures;

// A real https server for the names given, its certificate signed by an authority only a client told to
// (Trust) believes. An ArrangedNetwork whose Reaches is At sends every dial to it.
public sealed class ArrangedSite : IAsyncDisposable
{
    private readonly WebApplication _server;
    private readonly int _port;
    private readonly X509Certificate2 _authority;
    private readonly ConcurrentQueue<Asked> _asked;

    private ArrangedSite(WebApplication server, int port, X509Certificate2 authority, ConcurrentQueue<Asked> asked) =>
        (_server, _port, _authority, _asked) = (server, port, authority, asked);

    public sealed record Asked(string Method, string Host, string Path, IReadOnlyDictionary<string, string> Headers);

    public IPEndPoint At => new(IPAddress.Loopback, _port);

    public IReadOnlyList<Asked> Requests => [.. _asked];

    public static async Task<ArrangedSite> StartAsync(RequestDelegate answer, params string[] names)
    {
        var asked = new ConcurrentQueue<Asked>();
        var (authority, certificate) = Certificates(names);
        var (port, server) = await TestPort.StartWebAsync(port =>
        {
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, port, at => at.UseHttps(certificate)));
            var app = builder.Build();
            app.Run(context =>
            {
                var request = context.Request;
                asked.Enqueue(new Asked(request.Method, request.Host.Value ?? "", $"{request.Path}{request.QueryString}",
                    request.Headers.ToDictionary(h => h.Key, h => h.Value.ToString(), StringComparer.OrdinalIgnoreCase)));
                return answer(context);
            });
            return app;
        });
        return new ArrangedSite(server, port, authority, asked);
    }

    public SocketsHttpHandler Trust(SocketsHttpHandler handler)
    {
        handler.SslOptions.CertificateChainPolicy = new X509ChainPolicy
        {
            TrustMode = X509ChainTrustMode.CustomRootTrust, CustomTrustStore = { _authority }, RevocationMode = X509RevocationMode.NoCheck
        };
        return handler;
    }

    public async ValueTask DisposeAsync()
    {
        await _server.StopAsync(new CancellationToken(true));
        await _server.DisposeAsync();
        TestPort.Release(_port);
        _authority.Dispose();
    }

    private static (X509Certificate2 Authority, X509Certificate2 Site) Certificates(IReadOnlyList<string> sites)
    {
        var from = DateTimeOffset.UtcNow.AddDays(-1);
        var until = DateTimeOffset.UtcNow.AddDays(2);
        using var authorityKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var authority = new CertificateRequest("CN=Test authority", authorityKey, HashAlgorithmName.SHA256);
        authority.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        var root = authority.CreateSelfSigned(from, until);

        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var site = new CertificateRequest($"CN={sites[0]}", key, HashAlgorithmName.SHA256);
        var names = new SubjectAlternativeNameBuilder();
        sites.ToList().ForEach(names.AddDnsName);
        site.CertificateExtensions.Add(names.Build());
        using var signed = site.Create(root, from, until.AddHours(-1), RandomNumberGenerator.GetBytes(8));
        using var withKey = signed.CopyWithPrivateKey(key);
        return (root, X509CertificateLoader.LoadPkcs12(withKey.Export(X509ContentType.Pfx), null));
    }
}