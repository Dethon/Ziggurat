using System.Net;
using Domain.DTOs.Voice;
using Domain.Exceptions;
using Infrastructure.Clients.Voice;
using Shouldly;

namespace Tests.Unit.Infrastructure.Clients.Voice;

public class HttpAlertDismisserTests
{
    [Fact]
    public async Task DismissAllAsync_PostsDismissWithTokenAndDeserializesAlerts()
    {
        var handler = new VoiceHubStubHandler(_ => VoiceHubStubHandler.Json(
            HttpStatusCode.OK, new List<DismissedAlert> { new("pasta", AnnounceKind.Timer) }));
        var sut = new HttpAlertDismisser(VoiceHubStubHandler.Factory(handler), "secret");

        var result = await sut.DismissAllAsync(CancellationToken.None);

        handler.LastRequest!.Method.ShouldBe(HttpMethod.Post);
        handler.LastRequest.RequestUri!.AbsolutePath.ShouldBe("/api/voice/dismiss");
        handler.LastRequest.Headers.GetValues("X-Announce-Token").ShouldContain("secret");
        result.ShouldContain(d => d.Text == "pasta" && d.Kind == AnnounceKind.Timer);
    }

    // The hub's error is its answer, typed as every hub adapter types it, never a raw HTTP exception.
    [Fact]
    public async Task DismissAllAsync_ErrorStatus_ThrowsVoiceHubRejected_CarryingTheStatus()
    {
        var handler = new VoiceHubStubHandler(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized));
        var sut = new HttpAlertDismisser(VoiceHubStubHandler.Factory(handler), "secret");

        var ex = await Should.ThrowAsync<VoiceHubRejectedException>(() => sut.DismissAllAsync(CancellationToken.None));

        ex.StatusCode.ShouldBe(401);
    }
}