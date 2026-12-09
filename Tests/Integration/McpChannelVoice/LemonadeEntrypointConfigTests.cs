using System.Text.Json.Nodes;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.McpChannelVoice;

// Pins the config.json that DockerCompose/lemonade/entrypoint.sh writes for lemond, via the
// STT_CONFIG_ONLY seam (no server start, no model pull): the STT_BACKEND device mapping plus
// the whispercpp.args line that restores the Wyoming-era decode-quality flags (Silero VAD,
// Castilian initial prompt, beam size). The script is bind-mounted from the repo, so this
// tests the working tree, not whatever entrypoint the image was built with. Runs with
// --network none: VAD-model presence is controlled by seeding the file, and the download
// path degrades to no-VAD (fail-open) instead of hitting the network. LemonadeImageFixture
// provisions lemonade:latest (building it when missing), so the only skips left are a
// non-Linux host and an unusable docker. One container serves the class (LemonadeEntrypointShell),
// and each case runs the script in it with a config directory of its own: a container a case was
// twenty-one starts and removals, some five seconds of a core each to Docker alone.
public class LemonadeEntrypointConfigTests(LemonadeEntrypointShell shell) : IClassFixture<LemonadeEntrypointShell>
{
    private const string VadModelFile = "ggml-silero-v5.1.2.bin";

    private readonly string _configDir = shell.NewConfigDirectory();

    private void SeedVadModel()
    {
        var vadDir = Path.Combine(_configDir, "vad");
        Directory.CreateDirectory(vadDir);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(vadDir, (UnixFileMode)0b111_111_111);
        }
        File.WriteAllBytes(Path.Combine(vadDir, VadModelFile), [1, 2, 3]);
    }

    private JsonObject RunEntrypoint(params (string Key, string Value)[] env)
    {
        var result = RunEntrypointRaw(env);
        result.Exit.ShouldBe(0, $"entrypoint failed: {result.StdErr}");

        var config = File.ReadAllText(Path.Combine(_configDir, "config.json"));
        return JsonNode.Parse(config)!.AsObject();
    }

    private (int Exit, string StdOut, string StdErr) RunEntrypointRaw(
        params (string Key, string Value)[] env)
    {
        // The entrypoint is a Linux shell run through a Linux container over a unix-mode bind
        // mount; only assert it on a Linux host rather than hard-failing elsewhere.
        Skip.IfNot(OperatingSystem.IsLinux(), "lemonade entrypoint test requires a Linux docker host");
        Skip.If(shell.SkipReason is not null, shell.SkipReason);

        return shell.RunEntrypoint(_configDir, env);
    }

    // The pre-pull payload is echoed before the STT_CONFIG_ONLY seam precisely so it can be
    // asserted without starting the server or reaching a registry.
    private JsonObject PullPayload(params (string Key, string Value)[] env)
    {
        var result = RunEntrypointRaw(env);
        result.Exit.ShouldBe(0, $"entrypoint failed: {result.StdErr}");

        var line = result.StdOut
            .Split('\n')
            .Single(l => l.StartsWith("lemonade: stt pull payload=", StringComparison.Ordinal));
        return JsonNode.Parse(line["lemonade: stt pull payload=".Length..])!.AsObject();
    }

    private static string WhisperArgs(JsonObject config) =>
        config["whispercpp"]!["args"]!.GetValue<string>();

    [SkippableFact]
    public void Entrypoint_Defaults_RestoreVadPromptAndBeamSize()
    {
        SeedVadModel();

        var config = RunEntrypoint(("STT_BACKEND", "cpu"));

        config["whispercpp"]!["backend"]!.GetValue<string>().ShouldBe("cpu");
        var whisperArgs = WhisperArgs(config);
        whisperArgs.ShouldContain("--beam-size 5");
        whisperArgs.ShouldContain("--prompt \"Asistente de voz en español de España");
        // The prompt must stay free of meta-language: "p. ej. Valladolid." was observed being
        // emitted verbatim as a transcript on short, quiet audio.
        whisperArgs.ShouldNotContain("p. ej.");
        whisperArgs.ShouldContain($"--vad --vad-model /cfg/vad/{VadModelFile} --vad-threshold 0.6");
    }

    [SkippableFact]
    public void Entrypoint_EmptyDecodeKnobs_DisableTheirFlags()
    {
        SeedVadModel();

        var whisperArgs = WhisperArgs(RunEntrypoint(
            ("STT_BACKEND", "cpu"),
            ("STT_SUPPRESS_NST", ""),
            ("STT_BEST_OF", ""),
            ("STT_VAD_SPEECH_PAD_MS", ""),
            ("STT_VAD_MIN_SPEECH_MS", "")));

        whisperArgs.ShouldNotContain("--suppress-nst");
        whisperArgs.ShouldNotContain("--best-of");
        whisperArgs.ShouldNotContain("--vad-speech-pad-ms");
        whisperArgs.ShouldNotContain("--vad-min-speech-duration-ms");
        whisperArgs.ShouldContain("--vad --vad-model");
    }

    [SkippableFact]
    public void Entrypoint_DecodeOverrides_PropagateToArgs()
    {
        SeedVadModel();

        var whisperArgs = WhisperArgs(RunEntrypoint(
            ("STT_BACKEND", "cpu"),
            ("STT_BEST_OF", "3"),
            ("STT_VAD_SPEECH_PAD_MS", "80"),
            ("STT_VAD_MIN_SPEECH_MS", "200")));

        whisperArgs.ShouldContain("--best-of 3");
        whisperArgs.ShouldContain("--vad-speech-pad-ms 80");
        whisperArgs.ShouldContain("--vad-min-speech-duration-ms 200");
    }

    [SkippableFact]
    public void Entrypoint_EmptyKnobs_DisableTheirFlags()
    {
        SeedVadModel();

        var config = RunEntrypoint(
            ("STT_BACKEND", "cpu"),
            ("STT_VAD_THRESHOLD", ""),
            ("STT_INITIAL_PROMPT", ""));

        var whisperArgs = WhisperArgs(config);
        whisperArgs.ShouldContain("--beam-size 5");
        whisperArgs.ShouldNotContain("--vad");
        whisperArgs.ShouldNotContain("--prompt");
    }

    [SkippableFact]
    public void Entrypoint_Overrides_PropagateToArgs()
    {
        SeedVadModel();

        var config = RunEntrypoint(
            ("STT_BACKEND", "cpu"),
            ("STT_BEAM_SIZE", "3"),
            ("STT_VAD_THRESHOLD", "0.7"),
            ("STT_INITIAL_PROMPT", "hola caracola"));

        var whisperArgs = WhisperArgs(config);
        whisperArgs.ShouldContain("--beam-size 3");
        whisperArgs.ShouldContain("--vad-threshold 0.7");
        whisperArgs.ShouldContain("--prompt \"hola caracola\"");
    }

    [SkippableFact]
    public void Entrypoint_VadModelUnavailable_FailsOpenWithoutVad()
    {
        // No seeded model + --network none: the download can't succeed, so the entrypoint
        // must start whisper without VAD rather than crash-loop the container.
        var config = RunEntrypoint(("STT_BACKEND", "cpu"));

        var whisperArgs = WhisperArgs(config);
        whisperArgs.ShouldNotContain("--vad");
        whisperArgs.ShouldContain("--beam-size 5");
        whisperArgs.ShouldContain("--prompt \"Asistente de voz");
    }

    // Every caller asks for verbose_json for its avg_logprob, and whisper-server answers it with a
    // second encoder pass for language_probabilities that nothing reads — 0.55 s of a 1.2 s decode
    // on prod's iGPU. Lemonade forwards no per-request field to turn it off, so it is off for the
    // server whatever else a boot sets, VAD or none.
    [SkippableFact]
    public void Entrypoint_AnyKnobs_TurnsOffTheLanguageProbabilitiesPass()
    {
        SeedVadModel();
        var defaults = WhisperArgs(RunEntrypoint(("STT_BACKEND", "cpu")));
        var everyKnobEmpty = WhisperArgs(RunEntrypoint(
            ("STT_BACKEND", "cpu"),
            ("STT_BEAM_SIZE", ""),
            ("STT_BEST_OF", ""),
            ("STT_SUPPRESS_NST", ""),
            ("STT_VAD_THRESHOLD", ""),
            ("STT_INITIAL_PROMPT", "")));

        defaults.ShouldContain("--no-language-probabilities");
        everyKnobEmpty.ShouldContain("--no-language-probabilities");
    }

    // The embeddings are llama.cpp's, which Lemonade runs on whichever backend it picks unless told.
    // A host with an NVIDIA GPU and no Vulkan device (WSL) picks the CPU, where memory's embeddings
    // timed out under a few turns at once; LLAMACPP_BACKEND puts them on CUDA, and unset leaves
    // Lemonade's own choice alone.
    [SkippableFact]
    public void Entrypoint_LlamacppBackend_IsWrittenOnlyWhenNamed()
    {
        SeedVadModel();

        var named = RunEntrypoint(("STT_BACKEND", "cpu"), ("LLAMACPP_BACKEND", "cuda"));
        var unnamed = RunEntrypoint(("STT_BACKEND", "cpu"));

        named["llamacpp"]!["backend"]!.GetValue<string>().ShouldBe("cuda");
        unnamed.ContainsKey("llamacpp").ShouldBeFalse();
    }

    // A built-in model is already in Lemonade's registry, so naming it is the whole request —
    // sending registration fields for one would claim ownership of a name we do not own.
    [SkippableFact]
    public void Entrypoint_BuiltInModel_PullsByNameAlone()
    {
        SeedVadModel();

        var payload = PullPayload(("STT_BACKEND", "cpu"), ("STT_MODEL", "Whisper-Large-v3-Turbo"));

        payload["model_name"]!.GetValue<string>().ShouldBe("Whisper-Large-v3-Turbo");
        payload.ContainsKey("recipe").ShouldBeFalse();
        payload.ContainsKey("checkpoints").ShouldBeFalse();
    }

    // A `user.` model is in no registry until we put it there, and /api/v1/pull doubles as the
    // registration endpoint: without recipe + checkpoints it answers a 400 demanding the very
    // `user.` namespace it was already given.
    [SkippableFact]
    public void Entrypoint_UserModel_RegistersItsCheckpointOnPull()
    {
        SeedVadModel();

        var payload = PullPayload(
            ("STT_BACKEND", "cpu"),
            ("STT_MODEL", "user.Whisper-Large-v3-Turbo-ES"),
            ("STT_MODEL_CHECKPOINT", "some-org/some-repo:ggml-model.bin"));

        payload["model_name"]!.GetValue<string>().ShouldBe("user.Whisper-Large-v3-Turbo-ES");
        payload["recipe"]!.GetValue<string>().ShouldBe("whispercpp");
        payload["checkpoints"]!["main"]!.GetValue<string>().ShouldBe("some-org/some-repo:ggml-model.bin");
    }

    // Config error, not a network blip: an unregisterable user model would start a container whose
    // every transcription 400s, so it fails at boot naming the variable that is missing.
    [SkippableFact]
    public void Entrypoint_UserModelWithoutCheckpoint_FailsFast()
    {
        SeedVadModel();

        var result = RunEntrypointRaw(
            ("STT_BACKEND", "cpu"), ("STT_MODEL", "user.Whisper-Large-v3-Turbo-ES"));

        result.Exit.ShouldNotBe(0);
        result.StdErr.ShouldContain("STT_MODEL_CHECKPOINT");
    }

    // Everything this container serves is pinned, not merely pre-pulled: Lemonade's eviction
    // score favours dropping fast-loading models, and an unpinned model that merely looks warmed
    // can be evicted — the next utterance, recall or reply then pays the several-second load the
    // warmup exists to remove. The pin payloads are echoed before the STT_CONFIG_ONLY seam like
    // the pull payload, so the set is assertable without a server or registry.
    [SkippableFact]
    public void Entrypoint_PinsEveryModelItServes()
    {
        SeedVadModel();

        var pins = PinPayloads(("STT_BACKEND", "cpu"));

        pins.Keys.ShouldBe(
            ["Whisper-Large-v3-Turbo", "Qwen3-Embedding-0.6B-GGUF", "kokoro-v1"], ignoreOrder: true);
        pins.Values.ShouldAllBe(pinned => pinned);
    }

    [SkippableFact]
    public void Entrypoint_ModelOverrides_PinTheOverriddenNames()
    {
        SeedVadModel();

        var pins = PinPayloads(
            ("STT_BACKEND", "cpu"),
            ("STT_MODEL", "Whisper-Medium"),
            ("EMBEDDING_MODEL", "some-embedding"),
            ("TTS_MODEL", "some-voice"));

        pins.Keys.ShouldBe(["Whisper-Medium", "some-embedding", "some-voice"], ignoreOrder: true);
    }

    // One image, two jobs: a household's kit runs it for speech and the deployment for memory's
    // embeddings. A model set empty is one this container does not serve — never pulled, never
    // pinned — so neither holds the other's models in memory.
    [SkippableFact]
    public void Entrypoint_TheDeploymentsLemonade_ServesEmbeddingsAlone()
    {
        var result = RunEntrypointRaw(("STT_BACKEND", "cpu"), ("STT_MODEL", ""), ("TTS_MODEL", ""));

        result.Exit.ShouldBe(0, $"entrypoint failed: {result.StdErr}");
        result.StdOut.ShouldNotContain("lemonade: stt pull payload=");
        PinPayloads(("STT_BACKEND", "cpu"), ("STT_MODEL", ""), ("TTS_MODEL", "")).Keys
            .ShouldBe(["Qwen3-Embedding-0.6B-GGUF"]);
    }

    [SkippableFact]
    public void Entrypoint_AHouseholdsLemonade_ServesSpeechAlone()
    {
        SeedVadModel();

        var pins = PinPayloads(("STT_BACKEND", "cpu"), ("EMBEDDING_MODEL", ""));

        pins.Keys.ShouldBe(["Whisper-Large-v3-Turbo", "kokoro-v1"], ignoreOrder: true);
    }

    private Dictionary<string, bool> PinPayloads(params (string Key, string Value)[] env)
    {
        var result = RunEntrypointRaw(env);
        result.Exit.ShouldBe(0, $"entrypoint failed: {result.StdErr}");

        return result.StdOut
            .Split('\n')
            .Where(l => l.StartsWith("lemonade: pin payload=", StringComparison.Ordinal))
            .Select(l => JsonNode.Parse(l["lemonade: pin payload=".Length..])!.AsObject())
            .ToDictionary(
                p => p["model_name"]!.GetValue<string>(),
                p => p["pinned"]!.GetValue<bool>());
    }

    // Auto-tune resolves the context to the loaded model's maximum, 32768 for Qwen3-Embedding-0.6B,
    // and llama.cpp allocates that whole KV cache up front: measured on prod, a model with under a
    // gigabyte of weights held 1.9 GiB of the iGPU's 4 GiB carveout and spilled 2.7 GiB into GTT,
    // with whisper already resident. Nothing here embeds more than a memory statement, a forget
    // query or a three-user-turn recall window.
    [SkippableFact]
    public void Entrypoint_Defaults_PinTheEmbeddingContextSize()
    {
        SeedVadModel();

        var config = RunEntrypoint(("STT_BACKEND", "cpu"));

        config["ctx_size"]!.GetValue<int>().ShouldBe(8192);
    }

    [SkippableFact]
    public void Entrypoint_CtxSizeOverride_PropagatesToConfig()
    {
        SeedVadModel();

        var config = RunEntrypoint(("STT_BACKEND", "cpu"), ("EMBEDDING_CTX_SIZE", "16384"));

        config["ctx_size"]!.GetValue<int>().ShouldBe(16384);
    }

    // Omitting the key entirely is the way back to auto-tune, for an operator who wants the model's
    // maximum again without editing a config lemond rewrites on every boot.
    [SkippableFact]
    public void Entrypoint_CtxSizeEmpty_LeavesAutoTuneAlone()
    {
        SeedVadModel();

        var config = RunEntrypoint(("STT_BACKEND", "cpu"), ("EMBEDDING_CTX_SIZE", ""));

        config.ContainsKey("ctx_size").ShouldBeFalse();
    }

    // ctx_size alone does not survive boot: a config arriving without config_version reads as one
    // that predates auto-tune, and lemond migrates the value away ("Migrating config: ctx_size
    // 4096 -> -1 (auto-tune enabled)"). Declaring the version is what makes the setting stick.
    [SkippableFact]
    public void Entrypoint_DeclaresTheConfigVersion_SoCtxSizeSurvivesMigration()
    {
        SeedVadModel();

        var config = RunEntrypoint(("STT_BACKEND", "cpu"));

        config["config_version"]!.GetValue<int>().ShouldBe(2);
    }

    // --ctx-size is on lemond's reserved list, and a reserved argument is not ignored: the model
    // fails to load and every embedding request 500s. This cost a production outage, so it is
    // pinned rather than left to a comment.
    [SkippableFact]
    public void Entrypoint_PassesNoReservedLlamaArgs()
    {
        SeedVadModel();

        var config = RunEntrypoint(("STT_BACKEND", "cpu"));

        (config["llamacpp"]?["args"]?.GetValue<string>() ?? "").ShouldNotContain("--ctx-size");
    }

    [SkippableFact]
    public void Entrypoint_GpuBackend_MapsToVulkan()
    {
        SeedVadModel();

        var config = RunEntrypoint(("STT_BACKEND", "gpu"));

        config["whispercpp"]!["backend"]!.GetValue<string>().ShouldBe("vulkan");
    }
}

// The lemonade image idling as root, with no network and the working tree's entrypoint mounted, and
// beneath /cfgs a directory each case writes its config to. A case runs the script as the image's own
// user, with /cfg (the path its config names) a link to its directory: the cases of a class run one
// at a time.
public sealed class LemonadeEntrypointShell : IAsyncLifetime
{
    private readonly HostMountDirectory _mount = HostMountDirectory.Claim("lemonade-entrypoint");
    private readonly string _name = $"lemonade-entrypoint-{Guid.NewGuid():N}";

    public string? SkipReason { get; private set; }

    public async Task InitializeAsync()
    {
        if (!OperatingSystem.IsLinux() || (SkipReason = await LemonadeImageFixture.EnsureAsync()) is not null)
        {
            return;
        }

        // The image runs as UID 10001, which writes the cases' directories.
        File.SetUnixFileMode(_mount.Path, (UnixFileMode)0b111_111_111);
        var script = Path.Combine(E2E.Fixtures.TestHelpers.FindSolutionRoot(), "DockerCompose", "lemonade", "entrypoint.sh");
        var started = Docker(
        [
            "run", "-d", "--name", _name, "--network", "none", "--user", "0",
            .. TestContainers.LabelArgs("lemonade-entrypoint"),
            "--entrypoint", "sleep",
            "-v", $"{script}:/entrypoint.sh:ro",
            "-v", $"{_mount.Path}:/cfgs",
            LemonadeImageFixture.Image, "infinity"
        ]);
        started.Exit.ShouldBe(0, started.StdErr);
    }

    public Task DisposeAsync()
    {
        if (SkipReason is null && OperatingSystem.IsLinux())
        {
            Docker(["rm", "-f", _name]);
        }

        _mount.Dispose();
        return Task.CompletedTask;
    }

    public string NewConfigDirectory()
    {
        var directory = Path.Combine(_mount.Path, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(directory, (UnixFileMode)0b111_111_111);
        }

        return directory;
    }

    public (int Exit, string StdOut, string StdErr) RunEntrypoint(string configDirectory, IEnumerable<(string Key, string Value)> env)
    {
        var linked = Docker(["exec", "--user", "0", _name, "ln", "-sfn", $"/cfgs/{Path.GetFileName(configDirectory)}", "/cfg"]);
        linked.Exit.ShouldBe(0, linked.StdErr);
        List<string> args = ["exec", "--user", "lemonade", "-e", "STT_CONFIG_ONLY=1", "-e", "LEMONADE_CONFIG_DIR=/cfg"];
        foreach (var (key, value) in env)
        {
            args.AddRange(["-e", $"{key}={value}"]);
        }

        args.AddRange([_name, "sh", "/entrypoint.sh"]);
        return Docker(args);
    }

    private static (int Exit, string StdOut, string StdErr) Docker(IEnumerable<string> args)
    {
        var psi = new System.Diagnostics.ProcessStartInfo("docker")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        using var process = System.Diagnostics.Process.Start(psi)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        // The cap bounds a command that will never finish, not one a busy Docker is slow to start: a
        // minute was a claim about the machine, and a full suite running beside it broke it.
        process.WaitForExit(TimeSpan.FromMinutes(5)).ShouldBeTrue("docker timed out");
        return (process.ExitCode, stdout.Result, stderr.Result);
    }
}