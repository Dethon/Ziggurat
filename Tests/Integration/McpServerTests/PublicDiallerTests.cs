using System.Net;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using McpServerApps.Egress;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.McpServerTests;

// An HTTP client on the dialler, as a push send or a background fetch uses it for an address an app chose:
// public addresses alone, each judged once and dialled as judged, with TLS still holding the server to the
// name. The network below is arranged (ArrangedNetwork): every dial that gets that far reaches a real https
// server here, whose certificate is for site.example.org, from an authority the client is told to trust.
public sealed class PublicDiallerTests : IAsyncLifetime
{
    private const string Site = "site.example.org";
    private static readonly IPAddress _public = IPAddress.Parse("93.184.215.14");

    private readonly ArrangedNetwork _network = new();
    private readonly List<HttpRequestHeaders> _requests = [];
    private X509Certificate2 _authority = null!;
    private WebApplication _server = null!;
    private HttpClient _client = null!;

    private sealed record HttpRequestHeaders(string Path, string? Cookie, string? TraceParent);

    public async Task InitializeAsync()
    {
        (_authority, var certificate) = Certificates();
        (var port, _server) = await TestPort.StartWebAsync(port =>
        {
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, port, at => at.UseHttps(certificate)));
            var app = builder.Build();
            app.Run(async context =>
            {
                lock (_requests)
                {
                    _requests.Add(new HttpRequestHeaders(context.Request.Path, context.Request.Headers.Cookie, context.Request.Headers.TraceParent));
                }

                context.Response.Cookies.Append("kept", "never");
                if (context.Request.Path == "/moved")
                {
                    context.Response.Redirect($"https://{Site}/private");
                    return;
                }

                await context.Response.WriteAsync("hello");
            });
            return app;
        });
        _network.Reaches = new IPEndPoint(IPAddress.Loopback, port);

        var handler = new PublicDialler(_network).CreateHandler();
        handler.SslOptions.CertificateChainPolicy = new X509ChainPolicy
        {
            TrustMode = X509ChainTrustMode.CustomRootTrust, CustomTrustStore = { _authority }, RevocationMode = X509RevocationMode.NoCheck
        };
        _client = new HttpClient(handler);
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _server.DisposeAsync();
        await _network.DisposeAsync();
        _authority.Dispose();
    }

    [Fact]
    public async Task APublicSite_IsReachedAtTheAddressItWasJudgedOn_AndHeldToItsName()
    {
        _network.Answer(Site, _public);

        (await _client.GetStringAsync($"https://{Site}/")).ShouldBe("hello");

        _network.Dialled.ShouldBe([new IPEndPoint(_public, 443)]);
    }

    // The same server under another name: its certificate is not that name's.
    [Fact]
    public async Task AServerWhoseCertificateIsAnotherNames_IsSentNothing()
    {
        _network.Answer("other.example.org", _public);

        var refused = await Should.ThrowAsync<HttpRequestException>(_client.GetStringAsync("https://other.example.org/"));

        refused.InnerException.ShouldBeOfType<AuthenticationException>();
        Requests().ShouldBeEmpty();
    }

    [Theory]
    [InlineData("10.0.0.1", null)]
    [InlineData("192.168.5.45", null)]
    [InlineData("127.0.0.1", null)]
    [InlineData("localhost", "127.0.0.1")]
    [InlineData("[::1]", null)]
    [InlineData("169.254.169.254", null)]
    [InlineData("[::ffff:10.0.0.1]", null)]
    [InlineData("[64:ff9b::a00:1]", null)]
    [InlineData("2130706433", null)]
    [InlineData("0x7f.1", null)]
    [InlineData("host.docker.internal", "172.17.0.1")]
    [InlineData("redis", "172.18.0.2")]
    [InlineData("both.example.org", "10.0.0.7")]
    public async Task AnAddressThatIsNotAllPublic_IsRefused_AndNothingIsDialled(string host, string? resolvesTo)
    {
        if (resolvesTo is not null)
        {
            _network.Answer(host, host.StartsWith("both", StringComparison.Ordinal)
                ? [_public, IPAddress.Parse(resolvesTo)]
                : [IPAddress.Parse(resolvesTo)]);
        }

        await ShouldBeRefusedAsync($"https://{host}/");

        _network.Dialled.ShouldBeEmpty();
        Requests().ShouldBeEmpty();
    }

    // A new connection asks the name again and judges what it answers then; nothing is dialled on an answer
    // that was not judged.
    [Fact]
    public async Task ANameThatTurnsPrivate_IsDialledOnlyAtTheAddressThatWasJudged()
    {
        _network.Answer("site.example.org", _public);
        _network.Answer("site.example.org", IPAddress.Parse("192.168.5.45"));

        using (var first = new HttpRequestMessage(HttpMethod.Get, $"https://{Site}/"))
        {
            first.Headers.ConnectionClose = true;
            using var answered = await _client.SendAsync(first);
            (await answered.Content.ReadAsStringAsync()).ShouldBe("hello");
        }

        _network.Asked(Site).ShouldBe(1);
        _network.Dialled.ShouldBe([new IPEndPoint(_public, 443)]);

        await ShouldBeRefusedAsync($"https://{Site}/");
        _network.Dialled.Count.ShouldBe(1);
    }

    [Fact]
    public async Task ARedirect_IsAnswered_NeverFollowed_AndNoCookieOrTraceIsCarried()
    {
        _network.Answer(Site, _public);
        using var activity = new System.Diagnostics.Activity("outer").Start();

        using var moved = await _client.GetAsync($"https://{Site}/moved");
        using var again = await _client.GetAsync($"https://{Site}/");

        moved.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        Requests().Select(r => r.Path).ShouldBe(["/moved", "/"]);
        Requests().ShouldAllBe(r => string.IsNullOrEmpty(r.Cookie) && string.IsNullOrEmpty(r.TraceParent));
    }

    // A proxy would dial for it, judging nothing. The process's own is never set here: the suite shares it.
    [Fact]
    public void NoProxy_IsEverUsed() => new PublicDialler(_network).CreateHandler().UseProxy.ShouldBeFalse();

    private async Task ShouldBeRefusedAsync(string address) =>
        (await Should.ThrowAsync<HttpRequestException>(_client.GetStringAsync(address)))
        .InnerException.ShouldBeOfType<NotPublicAddressException>();

    private IReadOnlyList<HttpRequestHeaders> Requests()
    {
        lock (_requests)
        {
            return [.. _requests];
        }
    }

    private static (X509Certificate2 Authority, X509Certificate2 Site) Certificates()
    {
        var from = DateTimeOffset.UtcNow.AddDays(-1);
        var until = DateTimeOffset.UtcNow.AddDays(2);
        using var authorityKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var authority = new CertificateRequest("CN=Test authority", authorityKey, HashAlgorithmName.SHA256);
        authority.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        var root = authority.CreateSelfSigned(from, until);

        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var site = new CertificateRequest($"CN={Site}", key, HashAlgorithmName.SHA256);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName(Site);
        site.CertificateExtensions.Add(names.Build());
        using var signed = site.Create(root, from, until.AddHours(-1), RandomNumberGenerator.GetBytes(8));
        using var withKey = signed.CopyWithPrivateKey(key);
        return (root, X509CertificateLoader.LoadPkcs12(withKey.Export(X509ContentType.Pfx), null));
    }
}