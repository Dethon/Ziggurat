using System.Net;
using System.Runtime.CompilerServices;
using Domain.Contracts;
using Domain.DTOs.Metrics;
using Domain.DTOs.Tunnel;
using Domain.DTOs.Voice;
using Domain.Exceptions;
using Domain.Security;
using Domain.Security.Signing;
using Infrastructure.Clients.Voice;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Tests.Integration.Fixtures;
using Tests.Unit;

namespace Tests.Integration.Tunnels;

// Speech is the household's: the chat hub and Telegram, wired as they ship with the relay's endpoint
// on the agent as their voice server's address, have a recording read and a run of text said by the
// voice server of the household each request names, which is real and reached through its tunnel
// alone. A household with no voice server connected has no speech, and is told so apart from a
// whisper or a Kokoro that failed.
public class HouseholdSpeechRelayTests(RedisFixture redis) : IClassFixture<RedisFixture>, IAsyncLifetime
{
    private const string AgentCredential = "agent-credential";
    private const string Hub = "mcp-channel-signalr";
    private const string HubCredential = "hub-mcp-secret";
    private const string Telegram = "mcp-channel-telegram";
    private const string TelegramCredential = "telegram-mcp-secret";

    private readonly RecordingMetricsPublisher _metrics = new();
    private readonly string _keyDirectory = Path.Combine(Path.GetTempPath(), "tunnel-tests", Guid.NewGuid().ToString("N"));
    private readonly FakeTranscriber _whisper = new();
    private AccountsServer _accounts = null!;
    private RelayHost _relay = null!;
    private string _household = null!;

    public async Task InitializeAsync()
    {
        _accounts = await AccountsServer.StartAsync(s => s with
        {
            Callers = new Dictionary<string, string> { ["agent"] = AgentCredential },
            Redis = new() { ConnectionString = redis.ConnectionString }
        });
        _household = (await _accounts.MintOperatorAsync("Fran")).TenantId;
        _relay = await RelayHost.StartAsync(
            _accounts, AgentCredential, redis.ConnectionString,
            SigningKeyStore.Open(new SigningKeySettings { KeyDirectory = _keyDirectory }), _metrics,
            sharedServers: new Dictionary<string, string> { [Hub] = HubCredential, [Telegram] = TelegramCredential });
    }

    public async Task DisposeAsync()
    {
        await _relay.DisposeAsync();
        await _accounts.DisposeAsync();
        Directory.Delete(_keyDirectory, recursive: true);
    }

    [Fact]
    public async Task ADictation_IsReadByItsHouseholdsWhisper_WhichIsNeverToldAModel()
    {
        _whisper.Result = new() { Text = "enciende la luz", Language = "es", AvgLogProb = -0.2, AudioSeconds = 1.5 };
        await using var voice = await StartVoiceAsync();
        await using var hub = Channel(Hub, HubCredential, VoiceChannels.Web);

        var heard = await hub.GetRequiredService<IAudioTranscriber>().TranscribeAsync(
            new TranscriptionRequest
            {
                Audio = new byte[] { 1, 2, 3, 4 },
                MediaType = "audio/wav",
                FileName = "dictation-default.wav",
                Language = "es",
                Model = "the-deployments-idea-of-a-model",
                TenantId = _household
            },
            CancellationToken.None);

        heard.ShouldSatisfyAllConditions(
            h => h.Text.ShouldBe("enciende la luz"),
            h => h.AvgLogProb.ShouldBe(-0.2),
            h => h.AudioSeconds.ShouldBe(1.5));
        _whisper.Requests.ShouldHaveSingleItem().ShouldSatisfyAllConditions(
            r => r.Audio.ToArray().ShouldBe([1, 2, 3, 4]),
            r => r.MediaType.ShouldBe("audio/wav"),
            r => r.FileName.ShouldBe("dictation-default.wav"),
            r => r.Language.ShouldBe("es"),
            r => r.Model.ShouldBeNull());
    }

    // The page plays the start of a run while its end is still being made: the relay hands on each
    // block as the household's Kokoro makes it, never the whole run at its end.
    [Fact]
    public async Task ARunOfAReply_ArrivesAsItIsSaid_ForTheChannelThatAsked()
    {
        var kokoro = new PacedSpeech();
        await using var voice = await StartVoiceAsync(kokoro);
        await using var hub = Channel(Hub, HubCredential, VoiceChannels.Web);

        await using var run = hub.GetRequiredService<ITextToSpeech>()
            .SynthesizeAsync("Son las tres.", new SynthesisOptions { TenantId = _household }, CancellationToken.None)
            .GetAsyncEnumerator();
        (await run.MoveNextAsync()).ShouldBeTrue();
        var first = run.Current;
        kokoro.SaysTheRest();
        var rest = 0;
        while (await run.MoveNextAsync())
        {
            rest += run.Current.Data.Length;
        }

        first.Data.Length.ShouldBeGreaterThan(0);
        first.Format.SampleRateHz.ShouldBe(HouseholdSpeechProtocol.SampleRateHz);
        (first.Data.Length + rest).ShouldBe(PacedSpeech.Block * 2);
        kokoro.Said.ShouldHaveSingleItem().ShouldBe("Son las tres.");
        kokoro.Options.ShouldHaveSingleItem().Channel.ShouldBe(VoiceChannels.Web);
    }

    [Fact]
    public async Task APageThatStopsListening_StopsTheHouseholdsKokoro()
    {
        var kokoro = new PacedSpeech();
        await using var voice = await StartVoiceAsync(kokoro);
        await using var hub = Channel(Hub, HubCredential, VoiceChannels.Web);
        using var listening = new CancellationTokenSource();

        var run = hub.GetRequiredService<ITextToSpeech>()
            .SynthesizeAsync("Son las tres.", new SynthesisOptions { TenantId = _household }, listening.Token)
            .GetAsyncEnumerator();
        (await run.MoveNextAsync()).ShouldBeTrue();
        await listening.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(async () => await run.MoveNextAsync());
        await run.DisposeAsync();

        await Eventually.Until(() => kokoro.Stopped, "the household's Kokoro to be told nobody is listening");
    }

    [Fact]
    public async Task AHouseholdWithNoVoiceServerConnected_HasNoSpeech_AndIsNeverAnotherHouseholds()
    {
        await using var elsewhere = await StartVoiceAsync(household: await _accounts.SeedHouseholdAsync("Neighbours"));
        await using var hub = Channel(Hub, HubCredential, VoiceChannels.Web);

        (await hub.GetRequiredService<IHouseholdSpeech>().IsAvailableAsync(_household, CancellationToken.None))
            .ShouldBeFalse();
        await Should.ThrowAsync<HouseholdSpeechUnavailableException>(() =>
            hub.GetRequiredService<IAudioTranscriber>().TranscribeAsync(Recording(_household), CancellationToken.None));
        await Should.ThrowAsync<HouseholdSpeechUnavailableException>(async () =>
        {
            await foreach (var _ in hub.GetRequiredService<ITextToSpeech>().SynthesizeAsync(
                               "Hola.", new SynthesisOptions { TenantId = _household }, CancellationToken.None))
            {
            }
        });
        _whisper.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task AHouseholdWhoseVoiceServerIsConnected_HasSpeech()
    {
        await using var voice = await StartVoiceAsync();
        await using var hub = Channel(Hub, HubCredential, VoiceChannels.Web);

        (await hub.GetRequiredService<IHouseholdSpeech>().IsAvailableAsync(_household, CancellationToken.None))
            .ShouldBeTrue();
    }

    // Somebody acting for no household (a page whose session named none, a Telegram chat nobody
    // claimed) has no voice server to ask.
    [Fact]
    public async Task SpeechForNoHousehold_IsUnavailable_AndAsksNobody()
    {
        await using var voice = await StartVoiceAsync();
        await using var hub = Channel(Hub, HubCredential, VoiceChannels.Web);

        (await hub.GetRequiredService<IHouseholdSpeech>().IsAvailableAsync(null, CancellationToken.None))
            .ShouldBeFalse();
        await Should.ThrowAsync<HouseholdSpeechUnavailableException>(() =>
            hub.GetRequiredService<IAudioTranscriber>().TranscribeAsync(Recording(null), CancellationToken.None));
        _whisper.Requests.ShouldBeEmpty();
    }

    // The household's server is there and its whisper is not: that is a recording that could not be
    // read, said as one, never a household without speech.
    [Fact]
    public async Task AWhisperThatFails_IsAFailedReading_NotAHouseholdWithoutSpeech()
    {
        _whisper.Fails = new HttpRequestException("lemonade is loading");
        await using var voice = await StartVoiceAsync();
        await using var hub = Channel(Hub, HubCredential, VoiceChannels.Web);

        await Should.ThrowAsync<HttpRequestException>(() =>
            hub.GetRequiredService<IAudioTranscriber>().TranscribeAsync(Recording(_household), CancellationToken.None));
    }

    [Fact]
    public async Task ATelegramVoiceNote_IsReadByItsHouseholdsWhisper()
    {
        _whisper.Result = new() { Text = "compra pan" };
        await using var voice = await StartVoiceAsync();
        await using var telegram = Channel(Telegram, TelegramCredential, VoiceChannels.Telegram);

        var heard = await telegram.GetRequiredService<IAudioTranscriber>()
            .TranscribeAsync(Recording(_household), CancellationToken.None);

        heard.Text.ShouldBe("compra pan");
    }

    // Speech is all a channel may ask a household's voice server for: its satellites are rung by the
    // timers server and Sugary, and its tools by the agent.
    [Theory]
    [InlineData(Hub, HubCredential, "api/voice/announce")]
    [InlineData(Hub, HubCredential, "api/voice/speech/../dismiss")]
    [InlineData(Hub, HubCredential, "mcp")]
    [InlineData(Telegram, TelegramCredential, "api/voice/satellites")]
    public async Task AChannel_ReachesNothingOfTheVoiceServerButItsSpeech(string caller, string credential, string path)
    {
        await using var voice = await StartVoiceAsync();
        using var client = new HttpClient();
        using var request = new HttpRequestMessage(HttpMethod.Post,
            $"{_relay.Address}{RelayedCallProtocol.For(HouseholdServerNames.Voice)}/{path}");
        request.Headers.Add(RelayedCallProtocol.CallerHeader, caller);
        request.Headers.Add("Authorization", SharedSecret.Header(credential));
        request.Headers.Add(RelayedCallProtocol.HouseholdHeader, _household);

        (await client.SendAsync(request)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    private static TranscriptionRequest Recording(string? household) =>
        new() { Audio = new byte[] { 1, 2 }, MediaType = "audio/wav", TenantId = household };

    private async Task<TunnelledVoiceHub> StartVoiceAsync(ITextToSpeech? kokoro = null, string? household = null)
    {
        household ??= _household;
        var credential = await _accounts.MintTunnelCredentialAsync(household, HouseholdServerNames.Voice);
        var voice = await TunnelledVoiceHub.StartAsync(
            _relay.Hub, credential.Credential, HouseholdServerNames.Voice, kokoro, _whisper);
        await Eventually.Until(
            () => _relay.Registry.Find(household, HouseholdServerNames.Voice) is not null, "voice's tunnel opens");
        return voice;
    }

    // A channel server's speech as it ships: told its voice server is the relay's endpoint, its own
    // name as the agent dials it and its own /mcp credential.
    private ServiceProvider Channel(string name, string credential, string channel) =>
        new ServiceCollection()
            .AddLogging()
            .AddHouseholdSpeech(
                $"{_relay.Address}{RelayedCallProtocol.For(HouseholdServerNames.Voice)}/", name, credential, channel,
                TimeSpan.FromSeconds(30))
            .BuildServiceProvider();

    // Kokoro making a run in two blocks, the second only once the test has the first: what arrives
    // before SaysTheRest was streamed, not buffered to the run's end.
    private sealed class PacedSpeech : ITextToSpeech
    {
        public const int Block = 4096;

        private readonly TaskCompletionSource _rest = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public List<string> Said { get; } = [];
        public List<SynthesisOptions> Options { get; } = [];
        public volatile bool Stopped;

        public void SaysTheRest() => _rest.TrySetResult();

        public async IAsyncEnumerable<AudioChunk> SynthesizeAsync(
            string text, SynthesisOptions options, [EnumeratorCancellation] CancellationToken ct)
        {
            Said.Add(text);
            Options.Add(options);
            yield return Chunk();
            try
            {
                await _rest.Task.WaitAsync(ct);
            }
            catch (OperationCanceledException)
            {
                Stopped = true;
                throw;
            }

            yield return Chunk();
        }

        private static AudioChunk Chunk() => new()
        {
            Data = new byte[Block],
            Format = new AudioFormat { SampleRateHz = HouseholdSpeechProtocol.SampleRateHz, SampleWidthBytes = 2, Channels = 1 }
        };
    }
}