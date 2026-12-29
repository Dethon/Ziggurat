using System.Net;
using Domain.Contracts;
using Domain.DTOs.Metrics;
using Domain.DTOs.Voice;
using Domain.Exceptions;
using Infrastructure.Clients.Voice;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Tests.Unit.Infrastructure.Clients.Voice;

// What a channel makes of each way a household's voice server can answer for its speech: which
// answers mean the household has none, and which mean it was asked and did not manage.
public class HouseholdSpeechClientTests
{
    // 404 is a voice server from before it served speech: connected, and with none to offer.
    [Theory]
    [InlineData(HttpStatusCode.BadGateway)]
    [InlineData(HttpStatusCode.GatewayTimeout)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.NotFound)]
    public async Task AnAnswerThatMeansNoVoiceServerServesSpeech_IsAHouseholdWithoutSpeech(HttpStatusCode status)
    {
        await using var services = Answering(_ => new HttpResponseMessage(status));

        (await services.GetRequiredService<IHouseholdSpeech>().IsAvailableAsync("casa", CancellationToken.None))
            .ShouldBe(false);
        await Should.ThrowAsync<HouseholdSpeechUnavailableException>(() =>
            services.GetRequiredService<IAudioTranscriber>().TranscribeAsync(Recording, CancellationToken.None));
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.Unauthorized)]
    public async Task AnyOtherRefusal_IsSpeechThatFailed(HttpStatusCode status)
    {
        await using var services = Answering(_ => new HttpResponseMessage(status));

        (await services.GetRequiredService<IHouseholdSpeech>().IsAvailableAsync("casa", CancellationToken.None))
            .ShouldBeNull();
        (await Should.ThrowAsync<HttpRequestException>(() =>
                services.GetRequiredService<IAudioTranscriber>().TranscribeAsync(Recording, CancellationToken.None)))
            .StatusCode.ShouldBe(status);
    }

    // A machine too busy to answer in time has whatever speech it had.
    [Fact]
    public async Task AVoiceServerThatDoesNotAnswerInTime_SaysNothingOfWhatTheHouseholdHas()
    {
        await using var services = Answering(_ => throw new TaskCanceledException());

        (await services.GetRequiredService<IHouseholdSpeech>().IsAvailableAsync("casa", CancellationToken.None))
            .ShouldBeNull();
    }

    [Fact]
    public async Task AVoiceServerThatCannotBeDialled_IsAHouseholdWithoutSpeech()
    {
        await using var services = Over(() => new FailsBare());

        (await services.GetRequiredService<IHouseholdSpeech>().IsAvailableAsync("casa", CancellationToken.None))
            .ShouldBe(false);
        await Should.ThrowAsync<HouseholdSpeechUnavailableException>(async () =>
        {
            await foreach (var _ in services.GetRequiredService<ITextToSpeech>().SynthesizeAsync(
                               "Hola.", new SynthesisOptions { TenantId = "casa" }, CancellationToken.None))
            {
            }
        });
    }

    // A read ends wherever the network cut it; a sample cut in two would be played as noise.
    [Fact]
    public async Task ARunCutMidSample_IsHandedOnInWholeSamples()
    {
        await using var services = Answering(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new OneReadAtATime([1, 2, 3], [4, 5], [6]))
        });

        var chunks = await services.GetRequiredService<ITextToSpeech>()
            .SynthesizeAsync("Hola.", new SynthesisOptions { TenantId = "casa" }, CancellationToken.None)
            .Select(c => c.Data.ToArray())
            .ToListAsync();

        chunks.ShouldAllBe(c => c.Length % 2 == 0);
        chunks.SelectMany(c => c).ShouldBe([1, 2, 3, 4, 5, 6]);
    }

    private static TranscriptionRequest Recording =>
        new() { Audio = new byte[] { 1, 2 }, MediaType = "audio/wav", TenantId = "casa" };

    private static ServiceProvider Answering(Func<HttpRequestMessage, HttpResponseMessage> answer) =>
        Over(() => new Stub(answer));

    private static ServiceProvider Over(Func<HttpMessageHandler> handler)
    {
        var services = new ServiceCollection().AddLogging();
        services.AddHouseholdSpeech(
            "http://voice.test/", "mcp-channel-signalr", "secret", VoiceChannels.Web, TimeSpan.FromSeconds(30));
        services.AddHttpClient(HouseholdSpeechClient.ClientName)
            .ConfigurePrimaryHttpMessageHandler(handler);
        return services.BuildServiceProvider();
    }

    private sealed class Stub(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(answer(request));
    }

    private sealed class OneReadAtATime(params byte[][] reads) : Stream
    {
        private int _next;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_next == reads.Length)
            {
                return 0;
            }

            var read = reads[_next++];
            read.CopyTo(buffer, offset);
            return read.Length;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}