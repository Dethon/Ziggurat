using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Domain.Contracts;
using Domain.DTOs.Voice;
using McpChannelVoice.Services;
using McpChannelVoice.Services.Tse;
using McpChannelVoice.Services.Verification;
using McpChannelVoice.Settings;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.McpChannelVoice;

// The real tse-extractor service with the two fixture voices enrolled, spun up by TseExtractorFixture. The image is
// heavy and built locally, so where it cannot be had the fixture records a SkipReason and every test skips.
[Trait("Category", "External")]
public class TseExtractorServiceTests(TseExtractorFixture fixture) : IClassFixture<TseExtractorFixture>
{
    private static short[] Samples(string wav) =>
        WavCodec.Decode(File.ReadAllBytes(Path.Combine(TseExtractorFixture.Voices, wav)))
            .Data.ToArray().Chunk(2).Select(b => BitConverter.ToInt16(b)).ToArray();

    private static byte[] Wav(IEnumerable<short> samples) => WavCodec.Encode(
        [new AudioChunk { Data = samples.SelectMany(BitConverter.GetBytes).ToArray(), Format = AudioFormat.WyomingStandard }]);

    // One voice with the other talking over it from start to end, this much quieter.
    private static short[] Over(short[] voice, short[] other, double quieterDb)
    {
        var scale = Level(voice) / Level(other) * Math.Pow(10, -quieterDb / 20);
        return voice.Select((s, i) => (short)Math.Clamp(s + scale * other[i % other.Length], short.MinValue, short.MaxValue)).ToArray();
    }

    private static double Level(short[] samples) => Math.Sqrt(samples.Average(s => (double)s * s));

    // How much of a recording is the voice and how much is anything else, in dB, whatever its loudness.
    private static double Purity(short[] recording, short[] voice)
    {
        var scale = voice.Zip(recording, (v, r) => (double)v * r).Sum() / voice.Sum(v => (double)v * v);
        return 10 * Math.Log10(
            voice.Sum(v => scale * v * scale * v) / voice.Zip(recording, (v, r) => Math.Pow(r - scale * v, 2)).Sum());
    }

    private async Task<HttpResponseMessage> ExtractAsync(byte[] wav, string satellite = "test")
    {
        using var http = fixture.CreateHttpClient();
        return await http.PostAsync($"/extract?satellite={satellite}", new ByteArrayContent(wav));
    }

    [SkippableFact]
    public async Task Health_IsServedByGunicorn_AndNamesWhoIsEnrolled()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        using var http = fixture.CreateHttpClient();

        var response = await http.GetAsync("/health");

        // Flask's own server names itself otherwise.
        response.Headers.Server.ToString().ShouldContain("gunicorn");
        var health = await response.Content.ReadFromJsonAsync<JsonElement>();
        health.GetProperty("speakers").EnumerateArray().Select(s => s.GetString()).ShouldBe(["alice", "bob"]);
    }

    private static async Task<IReadOnlyDictionary<string, short[]>> VoicesAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("voices").EnumerateArray().ToDictionary(
            v => v.GetProperty("speaker").GetString()!,
            v => WavCodec.Decode(v.GetProperty("audio").GetBytesFromBase64())
                .Data.ToArray().Chunk(2).Select(b => BitConverter.ToInt16(b)).ToArray());

    [SkippableFact]
    public async Task TwoPeopleTalkingAtOnce_EachComeBackWithoutTheOther()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        var alice = Samples("alice-probe.wav");
        var both = Over(alice, Samples("bob-probe.wav"), quieterDb: 0);
        var bob = both.Zip(alice, (b, a) => (short)(b - a)).ToArray();

        var response = await ExtractAsync(Wav(both));

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        var voices = await VoicesAsync(response);
        voices.Keys.ShouldBe(["alice", "bob"], ignoreOrder: true);
        // As long as the recording: a clip cut short would lose the end of what was said.
        voices.Values.ShouldAllBe(v => v.Length == both.Length);
        voices.Values.ShouldAllBe(v => v.Max(s => Math.Abs((int)s)) > 25_000);
        Purity(voices["alice"], alice).ShouldBeGreaterThan(Purity(both, alice) + 4);
        Purity(voices["bob"], bob).ShouldBeGreaterThan(Purity(both, bob) + 4);
    }

    // Longer than is extracted from in one go.
    [SkippableFact]
    public async Task ALongRecording_ComesBackWhole_AndAsClearAtItsEnd()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        var probe = Samples("alice-probe.wav");
        var alice = Enumerable.Repeat(probe, 5).SelectMany(s => s).Take(11 * 16_000).ToArray();
        var both = Over(alice, Samples("bob-probe.wav"), quieterDb: 0);

        var voice = (await VoicesAsync(await ExtractAsync(Wav(both))))["alice"];

        voice.Length.ShouldBe(both.Length);
        Purity(voice[^48_000..], alice[^48_000..]).ShouldBeGreaterThan(Purity(both[^48_000..], alice[^48_000..]) + 4);
    }

    // The voices come back equally loud, so how loud each was is said beside them.
    [SkippableFact]
    public async Task EachVoice_SaysHowLoudItWasInTheRecording()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        var response = await ExtractAsync(Wav(Over(Samples("alice-probe.wav"), Samples("bob-probe.wav"), quieterDb: 10)));

        var levels = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("voices").EnumerateArray()
            .ToDictionary(v => v.GetProperty("speaker").GetString()!, v => v.GetProperty("levelDb").GetDouble());
        levels["alice"].ShouldBeInRange(-3, 1);
        (levels["alice"] - levels["bob"]).ShouldBeInRange(3, 14);
    }

    // What a wake sends to have the model read back into memory: a recording like any other, with nobody in it.
    [SkippableFact]
    public async Task Silence_StaysSilent()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        var response = await ExtractAsync(Wav(new short[8000]));

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await VoicesAsync(response)).Values.SelectMany(v => v).ShouldAllBe(s => s == 0);
    }

    [SkippableTheory]
    [InlineData(0)]
    [InlineData(100)]
    public async Task WhatIsNoRecording_IsRefused(int samples)
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        (await ExtractAsync(samples == 0 ? "not a wav"u8.ToArray() : Wav(new short[samples])))
            .StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [SkippableFact]
    public async Task ASatelliteThatAsksAgain_EndsItsQuestionBefore_AndNoOther()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        var tenSeconds = Wav(Enumerable.Repeat(Samples("alice-probe.wav"), 4).SelectMany(s => s).Take(160_000));

        var elsewhere = ExtractAsync(tenSeconds, "bedroom");
        var before = ExtractAsync(tenSeconds, "kitchen");
        await Task.Delay(300);
        var again = ExtractAsync(Wav(Samples("alice-probe.wav")), "kitchen");

        (await before).StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await again).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await elsewhere).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    // What it is all for, over the real models: a person speaking while another of the household does is still told,
    // and it is their words that are written down.
    [SkippableTheory]
    [InlineData("alice", "bob")]
    [InlineData("bob", "alice")]
    public async Task APersonTalkedOver_IsStillTold(string speaker, string other)
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        var (model, skipReason) = await SpeakerModel.GetAsync();
        Skip.If(model is null, skipReason);
        using var embedder = new OnnxSpeakerEmbedder(model!);
        var settings = new VoiceSettings
        {
            SpeakerVerification = new SpeakerVerificationSettings { Enabled = true },
            Tse = new TseSettings { Mode = TseMode.Always, Endpoint = fixture.BaseUrl }
        };
        var listener = new CaptureListener(
            new SpeakerVerifier(
                settings.SpeakerVerification,
                () => (embedder, [.. new SpeakerProfileStore(
                    fixture.VoicesPath, embedder, NullLogger<SpeakerProfileStore>.Instance).Load()]),
                NullLogger<SpeakerVerifier>.Instance),
            new TseExtractorClient(new HttpClient(), settings.Tse, NullLogger<TseExtractorClient>.Instance),
            settings, new TseAuditTrail(null, 0, TimeProvider.System, NullLogger<TseAuditTrail>.Instance),
            Mock.Of<IMetricsPublisher>(), NullLogger<CaptureListener>.Instance);
        var voice = Samples($"{speaker}-probe.wav");
        var both = Over(voice, Samples($"{other}-probe.wav"), quieterDb: 5);
        var capture = both.Chunk(320)
            .Select(c => new AudioChunk
            {
                Data = c.SelectMany(BitConverter.GetBytes).ToArray(),
                Format = AudioFormat.WyomingStandard
            }).ToList();

        var heard = await listener.HearAsync(
            new SatelliteSession("kitchen-01", new SatelliteConfig { Identity = "household", Room = "Kitchen" }),
            capture, new CaptureStats(3000, 900, voice.Length / 16, null), default);

        heard.Speaker.IdentifiedSpeaker.ShouldBe(speaker);
        var written = heard.Extracted!.SelectMany(c => c.Data.ToArray()).Chunk(2).Select(b => BitConverter.ToInt16(b)).ToArray();
        Purity(written, voice).ShouldBeGreaterThan(Purity(both, voice));
    }
}