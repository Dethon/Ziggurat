using System.Diagnostics;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using Infrastructure.Clients.Speech;
using Xunit.Abstractions;
using Xunit.Sdk;

namespace Tests.Integration.Fixtures;

// Spins the real lemonade STT/TTS server (DockerCompose/lemonade) as a testcontainer instead of
// leaning on a manually-run compose service. Forces the CPU whisper.cpp tier (STT_BACKEND=cpu) so
// the fixture is portable (its embeddings go to an NVIDIA card where Docker has one, NvidiaGpu) -- the test pins the transcription *contract*, not GPU throughput, so no
// /dev/dri passthrough is needed. The whisper + Kokoro models are multi-GB runtime downloads
// the compose stack provisions into DockerCompose/volumes/lemonade-*; we bind-mount those (the same
// paths the compose service uses) rather than re-download them inside a test, so their presence is a
// hard precondition. The image itself is not: LemonadeImageFixture builds it when it is missing.
// When Docker or the provisioned cache is unavailable the fixture records a SkipReason the tests
// gate on -- the External-category convention shared with the TSE/Camoufox container fixtures. That is
// for what the machine lacks: a container that has both and does not start fails its tests.
// One Lemonade container for every suite that needs one. Per-class fixtures meant xUnit ran
// three of them at once, each loading a model onto the same iGPU and each holding Lemonade's
// single per-type model slot, which made the suites fail together while passing alone.
[CollectionDefinition(Name)]
public class LemonadeCollection : ICollectionFixture<LemonadeFixture>
{
    public const string Name = "Lemonade";
}

public class LemonadeFixture(IMessageSink diagnostics) : IAsyncLifetime
{
    private const int LemonadePort = 13305;

    // The model the entrypoint pre-pulls for recall, and the width its vectors come back at.
    // Its Lemonade registry entry points at Qwen/Qwen3-Embedding-0.6B-GGUF, which is the HF
    // snapshot directory the compose stack provisions into the cache below.
    public const string EmbeddingModel = "Qwen3-Embedding-0.6B-GGUF";
    public const int EmbeddingDimension = 1024;
    private const string EmbeddingModelSnapshot = "models--Qwen--Qwen3-Embedding-0.6B-GGUF";

    // The smallest whisper the suite can ask for, and the reason the STT test is seconds rather
    // than the best part of a minute: production decodes with Whisper-Large-v3-Turbo, 1.6GB of
    // weights that load on the first request and then decode on CPU, and that one test was the
    // longest single thing in the whole run.
    //
    // What it pins is the shape of what comes back — that the verbose_json body carries the
    // avg_logprob and no_speech_prob the gibberish gate reads, at the scale the shipped thresholds
    // are cut against. A smaller model answers the same question about the same endpoint; it is a
    // worse transcriber, which is why the assertion on the text is only that there is some. It is
    // named here rather than left to the image default because the container pre-pulls this and the
    // client requests it, and voice's rule is that those two must agree or the warmed model is not
    // the one decoded with.
    public const string SttModel = "Whisper-Base";
    private const string SttModelFile = "ggml-base.bin";

    private IContainer? _container;

    public string? SkipReason { get; private set; }

    // What Docker said as it refused the card it lists, when it did: the embeddings then ran on the CPU.
    public string? CardWithheld { get; private set; }

    // Includes the /v1 suffix the OpenAiStt/TtsConfig defaults carry, so callers pass it straight
    // into OpenAiSttConfig.BaseUrl / OpenAiTtsConfig.BaseUrl.
    public string BaseUrl { get; private set; } = null!;

    // The host side of the config.json the entrypoint writes, inside the one mount that holds
    // lemond's persistent state.
    public string ConfigFile { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        var volumesDir = LocateProvisionedVolumes();
        if (volumesDir is null)
        {
            SkipReason = "lemonade model cache not provisioned at DockerCompose/volumes/lemonade-* "
                + "(build/run the lemonade compose service once to download the Whisper, Kokoro "
                + "and Qwen3 embedding models)";
            return;
        }

        ConfigFile = Path.Combine(volumesDir, "lemonade-recipe", "config.json");

        var imageSkipReason = await LemonadeImageFixture.EnsureAsync();
        if (imageSkipReason is not null)
        {
            SkipReason = imageSkipReason;
            return;
        }

        // Bind-mounted read-write at the same paths the compose service uses: the entrypoint
        // regenerates config.json into the recipe cache on every boot (as it does under compose),
        // and HF hub may touch lock files while loading a cached model. The models themselves are
        // never re-downloaded -- LocateProvisionedVolumes already proved they are present.
        var builder = TestContainers.Container(LemonadeImageFixture.Image)
            .WithPortBinding(LemonadePort, true)
            .WithEnvironment("STT_BACKEND", "cpu")
            .WithEnvironment("STT_MODEL", SttModel)
            .WithBindMount(Path.Combine(volumesDir, "lemonade-hf-cache"),
                "/opt/lemonade/.cache/huggingface", AccessMode.ReadWrite)
            .WithBindMount(Path.Combine(volumesDir, "lemonade-recipe"),
                "/opt/lemonade/.cache/lemonade", AccessMode.ReadWrite)
            .WithBindMount(Path.Combine(volumesDir, "lemonade-llama"),
                "/opt/lemonade/llama", AccessMode.ReadWrite)
            .WithWaitStrategy(Wait.ForUnixContainer()
                .UntilHttpRequestIsSucceeded(r => r.ForPort(LemonadePort).ForPath("/api/v1/health")));

        _container = await StartAsync(builder, withTheCard: NvidiaGpu.Available);
        BaseUrl = $"http://{_container.Hostname}:{_container.GetMappedPublicPort(LemonadePort)}/v1";
    }

    // The embeddings on the machine's NVIDIA card where Docker can hand it over, as the smoke stack runs
    // them (docker-compose.override.nvidia.yml); whisper stays on the CPU tier. A card Docker lists and
    // then refuses is a machine without one, which runs them on the CPU as any such machine does, and
    // says so (CardWithheld). That is judged on Docker's own refusal alone, never on the container's
    // output, which names the card whenever it was asked for: any other container that does not come up
    // fails its tests, with what it wrote (ContainerStart).
    //
    // Health flips ready as soon as the server answers; the whisper model only loads on the first decode
    // (paid by the test's own timeout, not here). The limit is generous anyway for a cold container and
    // the recipe binary's bring-up.
    private async Task<IContainer> StartAsync(ContainerBuilder builder, bool withTheCard)
    {
        var container = (withTheCard ? builder.WithTheCard().WithEnvironment("LLAMACPP_BACKEND", "cuda") : builder).Build();
        var refusal = Stopwatch.StartNew();
        try
        {
            await container.StartOrSayWhyAsync("lemonade", TimeSpan.FromMinutes(3));
            return container;
        }
        catch (ContainerStartFailure failure) when (withTheCard && failure.InnerException is { } dockers && NvidiaGpu.Withheld(dockers))
        {
            CardWithheld = $"{dockers.Message} (refused after {refusal.Elapsed.TotalSeconds:0.0} s)";
            // A run at the default verbosity prints a skip without its reason: this is where it says why.
            diagnostics.OnMessage(new DiagnosticMessage(
                "Docker lists the NVIDIA runtime and refused the card, so the Lemonade tests run on the CPU: {0}", CardWithheld));
            await container.DisposeAsync();
            return await StartAsync(builder, withTheCard: false);
        }
    }

    // The provisioned cache is a hard precondition: the whisper, Kokoro and embedding HF snapshots
    // (models are read from here) and the installed whisper.cpp recipe binary must all be present,
    // or the container would try to download them inside the test.
    private static string? LocateProvisionedVolumes()
    {
        var volumesDir = Path.Combine(
            E2E.Fixtures.TestHelpers.FindSolutionRoot(), "DockerCompose", "volumes");
        var hub = Path.Combine(volumesDir, "lemonade-hf-cache", "hub");
        var whisper = Path.Combine(hub, "models--ggerganov--whisper.cpp");
        // The named model itself, not merely the repo: the cache holds whichever checkpoints have
        // been pulled, and the entrypoint would quietly download a missing one inside the test.
        var provisioned = Directory.Exists(whisper)
            && Directory.EnumerateFiles(whisper, SttModelFile, SearchOption.AllDirectories).Any()
            && Directory.Exists(Path.Combine(hub, "models--mikkoph--kokoro-onnx"))
            && Directory.Exists(Path.Combine(hub, EmbeddingModelSnapshot))
            && Directory.Exists(Path.Combine(volumesDir, "lemonade-recipe", "bin", "whispercpp"));
        return provisioned ? volumesDir : null;
    }

    public async Task DisposeAsync()
    {
        if (_container is not null)
        {
            await _container.DisposeAsync();
        }
    }
}