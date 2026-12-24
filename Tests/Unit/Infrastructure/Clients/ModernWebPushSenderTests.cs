using System.Net;
using System.Security.Cryptography;
using Infrastructure.Clients.Push;
using Shouldly;

namespace Tests.Unit.Infrastructure.Clients;

// What a push service is told of how to deliver a push, which is all that says when a sleeping phone hears.
public sealed class ModernWebPushSenderTests
{
    private readonly RecordingHandler _pushService = new();

    // Google holds one of normal urgency while an Android phone sleeps, until somebody picks the phone up.
    [Fact]
    public async Task APush_IsUrgent_SoASleepingPhoneIsWokenForIt()
    {
        await SendAsync();

        _pushService.Header("Urgency").ShouldBe("high");
    }

    // An alarm for a phone switched off is not heard a day later; a reply waits as long as it is let.
    [Theory]
    [InlineData(120, "120")]
    [InlineData(null, "2419200")]
    public async Task APush_IsHeldForAsLongAsItIsWorthHearing(int? seconds, string ttl)
    {
        await SendAsync(seconds is { } held ? TimeSpan.FromSeconds(held) : null);

        _pushService.Header("TTL").ShouldBe(ttl);
    }

    private async Task SendAsync(TimeSpan? heldFor = null)
    {
        var phone = KeyPair();
        var server = KeyPair();
        var sut = new ModernWebPushSender(
            new HttpClient(_pushService), server.Public, server.Private, "mailto:operator@example.com");

        await sut.SendAsync(
            "https://push.example/phone", phone.Public,
            ModernWebPushSender.Base64UrlEncode(RandomNumberGenerator.GetBytes(16)), "{}", heldFor);
    }

    private static (string Public, string Private) KeyPair()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var made = key.ExportParameters(includePrivateParameters: true);
        return (ModernWebPushSender.Base64UrlEncode([0x04, .. made.Q.X!, .. made.Q.Y!]),
            ModernWebPushSender.Base64UrlEncode(made.D));
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        private HttpRequestMessage? _asked;

        public string Header(string name) => _asked!.Headers.GetValues(name).ShouldHaveSingleItem();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            _asked = request;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Created));
        }
    }
}