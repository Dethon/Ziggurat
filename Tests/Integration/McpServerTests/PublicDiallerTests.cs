using System.Net;
using System.Security.Authentication;
using McpServerApps.Egress;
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
    private ArrangedSite _site = null!;
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        _site = await ArrangedSite.StartAsync(async context =>
        {
            context.Response.Cookies.Append("kept", "never");
            if (context.Request.Path == "/moved")
            {
                context.Response.Redirect($"https://{Site}/private");
                return;
            }

            await context.Response.WriteAsync("hello");
        }, Site);
        _network.Reaches = _site.At;
        _client = new HttpClient(_site.Trust(new PublicDialler(_network).CreateHandler()));
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _site.DisposeAsync();
        await _network.DisposeAsync();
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
        _site.Requests.ShouldBeEmpty();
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
        _site.Requests.ShouldBeEmpty();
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
        _site.Requests.Select(r => r.Path).ShouldBe(["/moved", "/"]);
        _site.Requests.ShouldAllBe(r => !r.Headers.ContainsKey("Cookie") && !r.Headers.ContainsKey("traceparent"));
    }

    // A proxy would dial for it, judging nothing. The process's own is never set here: the suite shares it.
    [Fact]
    public void NoProxy_IsEverUsed() => new PublicDialler(_network).CreateHandler().UseProxy.ShouldBeFalse();

    private async Task ShouldBeRefusedAsync(string address) =>
        (await Should.ThrowAsync<HttpRequestException>(_client.GetStringAsync(address)))
        .InnerException.ShouldBeOfType<NotPublicAddressException>();
}