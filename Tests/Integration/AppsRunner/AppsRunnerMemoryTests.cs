using System.Globalization;
using Docker.DotNet.Models;
using Shouldly;
using Tests.E2E.Fixtures;
using Tests.Integration.Fixtures;
using Tests.Unit.Deployment;
using Xunit.Abstractions;

namespace Tests.Integration.AppsRunner;

// The gate the runner stands on: a script may take all the memory it can, by every way Deno's heap limit
// does not cover as well as the one it does, and neither the launcher nor the script straight after it
// notices. What each half of the launcher's answer is for was measured here (launcher.mjs, SCRIPT), and
// each failure it answers is rare: a few rounds in a thousand. These rounds keep the arrangement honest,
// but too few to meet one: 1,000 to 3,000 a kind (60 for the heap) stood behind it on 2026-11-30, with none
// failed, and thousands are run again on any change to it, Deno or the container's limits. One script runs
// at a time because the kernel, with four at once, now and then ended an ordinary one too.
[Collection(AppsRunnerLanes.Memory)]
public class AppsRunnerMemoryTests(AppsRunnerContainer runner, ITestOutputHelper output)
{

    // Each says how many megabytes it holds as it goes, and never ends by itself.
    private const string Heap =
        """
        const kept = [];
        for (let mb = 8; ; mb += 8) {
          kept.push(new Array(1024 * 1024).fill(mb + 0.5));
          console.log('holds', mb);
        }
        """;

    private const string TypedArrays =
        """
        const kept = [];
        for (let mb = 16; ; mb += 16) {
          kept.push(new Uint8Array(16 * 1024 * 1024).fill(1));
          console.log('holds', mb);
        }
        """;

    private const string Wasm =
        """
        const memory = new WebAssembly.Memory({ initial: 1, maximum: 65536 });
        for (let mb = 16; ; mb += 16) {
          const from = memory.grow(256) * 65536;
          new Uint8Array(memory.buffer, from).fill(1);
          console.log('holds', mb);
        }
        """;

    // A worker at a time, each with a heap and a runtime of its own and 4 MB it fills, all kept.
    private const string Workers =
        """
        const source = 'data:application/javascript,' + encodeURIComponent(
          'const kept = new Uint8Array(4 * 1024 * 1024).fill(1); postMessage(kept.length); setInterval(() => kept[0]++, 1000);');
        const kept = [];
        for (let mb = 4; ; mb += 4) {
          const worker = new Worker(source, { type: 'module' });
          kept.push(worker);
          await new Promise((started) => worker.onmessage = started);
          console.log('holds', mb);
        }
        """;

    // Threads before memory: workers that hold nothing, started as fast as they can be.
    private const string WorkerFlood =
        """
        const kept = [];
        for (let started = 1; ; started++) {
          kept.push(new Worker('data:application/javascript,setInterval(() => {}, 1000)', { type: 'module' }));
          if (started % 10 === 0) { console.log('holds', started); await new Promise((r) => setTimeout(r, 1)); }
        }
        """;

    // As much as a script may ordinarily need: 20 MB of its own, a worker, and a right answer.
    private const string Ordinary =
        """
        const mine = new Uint8Array(20 * 1024 * 1024).fill(3);
        const worker = new Worker('data:application/javascript,postMessage(4)', { type: 'module' });
        const four = await new Promise((said) => worker.onmessage = ({ data }) => said(data));
        worker.terminate();
        let sum = four;
        for (const value of mine) sum += value;
        console.log(`sum ${sum}`);
        """;

    [Theory]
    [InlineData(nameof(Heap), Heap, 3, 24, false)]
    [InlineData(nameof(TypedArrays), TypedArrays, 3, 128, true)]
    [InlineData(nameof(Wasm), Wasm, 3, 128, true)]
    [InlineData(nameof(Workers), Workers, 3, 40, true)]
    [InlineData(nameof(WorkerFlood), WorkerFlood, 3, 20, true)]
    public async Task AScriptExhaustingMemory_IsEnded_AndTheScriptStraightAfterItNeverNotices(
        string kind, string hog, int rounds, int atLeast, bool byTheKernel)
    {
        var launcher = await runner.LauncherAsync();
        var exhausted = 0;
        for (var round = 1; exhausted < rounds; round++)
        {
            round.ShouldBeLessThanOrEqualTo(rounds * 2, $"only {exhausted} of {rounds} took the memory in their time");
            var killedBefore = await runner.KilledForMemoryAsync();
            var (hogsEnd, hogsRun) = await ScriptRun.ToItsEndAsync(runner.Address, hog, TimeSpan.FromSeconds(25));
            var (end, run) = await ScriptRun.ToItsEndAsync(runner.Address, Ordinary);
            var killed = await runner.KilledForMemoryAsync() - killedBefore;

            var held = Held(hogsRun);
            output.WriteLine($"{kind} round {round}: held {held}, ended {hogsEnd["outcome"]}, kernel kills {killed}");
            end["outcome"]!.GetValue<string>().ShouldBe("done", $"the script straight after, round {round}");
            run.Logs.ShouldBe([$"sum {20 * 1024 * 1024 * 3 + 4}"]);
            // Stopped for its time first, as one is on a machine whose every core is busy, it took no memory to
            // speak of: its round shows nothing of the gate, so it is no round of it, and is held to all but that.
            if (hogsEnd["outcome"]!.GetValue<string>() == "deadline")
            {
                killed.ShouldBe(0, $"nothing was ended for memory, round {round}");
                continue;
            }

            hogsEnd["outcome"]!.GetValue<string>().ShouldBe("memory", $"round {round}");
            held.ShouldBeGreaterThanOrEqualTo(atLeast, "the memory was really taken");
            killed.ShouldBe(byTheKernel ? 1 : 0, "the kernel ends what the heap limit does not cover, and only that");
            exhausted++;
        }

        (await runner.LauncherAsync()).ShouldBe(launcher, "the same launcher ran every script");
    }

    // Where this container was the first to read Deno, as the deployed one is, the kernel could always take some
    // of it back. A script out of memory was then never ended: what it needed next was read off the disk again,
    // at whatever the disk could give, and everything on the machine waited for it. Kept in memory, none can be
    // taken. **No test here can be that first reader**, so the thousands of rounds run by hand are, and this
    // holds what they rest on: each kind starts on a Deno nothing has read, a copy of the file in a new image
    // layer with its cached pages dropped, with the container's disk reads capped.
    [Fact]
    public async Task DenosOwnFiles_AreAllKeptInMemory()
    {
        var (kept, files) = await runner.KeptInMemoryAsync();

        files.ShouldBeGreaterThan(90L << 20);
        kept.ShouldBeGreaterThanOrEqualTo(files);
        kept.ShouldBeLessThanOrEqualTo(DeploymentFiles.Compose().Service("apps-runner").LockedMemoryLimit);
    }

    // Locked is not there for good: the kernel may take locked pages of a file out of a mapping, as it split
    // what it cached them in, say. The deployment's launcher had lost a quarter of Deno's a minute after
    // it started, with all of it still locked. So they are kept again before each script.
    [Fact]
    public async Task WhatWasTakenOutOfMemory_IsBackBeforeAScriptRuns()
    {
        using var files = HostMountDirectory.Claim("apps-runner-files");
        await File.WriteAllTextAsync(Path.Combine(files.Path, "taken.mjs"), TakenOnceKept);
        var taken = new AppsRunnerContainer { Files = files.Path, StartedFrom = "taken.mjs" };
        try
        {
            await taken.InitializeAsync();
            var (kept, all) = await taken.KeptInMemoryAsync();
            kept.ShouldBeLessThan(all / 2, "they were taken");

            var (end, run) = await ScriptRun.ToItsEndAsync(taken.Address, Ordinary);

            end["outcome"]!.GetValue<string>().ShouldBe("done");
            run.Logs.ShouldBe([$"sum {20 * 1024 * 1024 * 3 + 4}"]);
            (await taken.KeptInMemoryAsync()).Kept.ShouldBeGreaterThanOrEqualTo(all);
        }
        finally
        {
            await taken.DisposeAsync();
        }
    }

    // The launcher, but for what happens once each file is first kept: its pages are taken out of the mapping,
    // which stays locked (MADV_DONTNEED_LOCKED).
    private const string TakenOnceKept =
        """
        const open = Deno.dlopen;
        Deno.dlopen = (path, symbols) => {
          const libc = open(path, symbols).symbols;
          const { madvise } = open(path, { madvise: { parameters: ["pointer", "usize", "i32"], result: "i32" } }).symbols;
          const taken = new Set();
          const given = Object.fromEntries(Object.keys(symbols).map((name) => [name, libc[name]]));
          given.mlock = (at, size) => {
            const kept = libc.mlock(at, size);
            if (!taken.has(at)) {
              taken.add(at);
              if (madvise(at, size, 24) !== 0) throw new Error("nothing was taken");
            }
            return kept;
          };
          return { symbols: given };
        };
        await import("/runner/launcher.mjs");
        """;

    // One that may not keep them takes no script.
    [Fact]
    public async Task ARunnerThatCannotKeepThem_DoesNotStart()
    {
        await using var container = TestContainers.Container(E2EImages.AppsRunner.ImageName, "apps-runner-unkept")
            .WithCreateParameterModifier(create =>
                create.HostConfig!.Ulimits = [new Ulimit { Name = "memlock", Soft = 1 << 20, Hard = 1 << 20 }])
            .WithWaitStrategy(TestContainers.OneShot())
            .Build();

        await container.StartPatientlyAsync();

        (await container.GetExitCodeAsync()).ShouldNotBe(0);
        (await container.GetLogsAsync()).Stderr.ShouldContain("could not be kept in memory");
    }

    // The file cache is the container's too, and is given back as it is needed: counted, what was left for a
    // script was a few answers nobody read away from starting none at all. Its own container, since the
    // deployed one can write nothing to cache.
    [Fact]
    public async Task AContainerFullOfCachedFiles_StartsAScriptAtOnce()
    {
        using var files = HostMountDirectory.Claim("apps-runner-files");
        MakeWritableByAnyone(files.Path);
        var cached = new AppsRunnerContainer { Files = files.Path };
        try
        {
            await cached.InitializeAsync();
            // Filled again until it holds that much: a machine short of memory (building images, say) takes
            // cache back from every container, this one's before it was counted.
            long held = 0;
            for (var fill = 0; fill < 3 && held <= 128 * 1024 * 1024; fill++)
            {
                held = await cached.CacheFilesAsync(200);
            }

            held.ShouldBeGreaterThan(128 * 1024 * 1024, "more than may be in use as a script starts");

            var (end, run) = await ScriptRun.ToItsEndAsync(cached.Address, Ordinary);

            end["outcome"]!.GetValue<string>().ShouldBe("done");
            run.Logs.ShouldBe([$"sum {20 * 1024 * 1024 * 3 + 4}"]);
        }
        finally
        {
            await cached.DisposeAsync();
        }
    }

    // The container's user is the image's, and nobody here.
    private static void MakeWritableByAnyone(string directory)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(directory, (UnixFileMode)0b111_111_111);
        }
    }

    private static int Held(ScriptRun run) => run.Logs
        .Where(log => log.StartsWith("holds ", StringComparison.Ordinal))
        .Select(log => int.Parse(log["holds ".Length..], CultureInfo.InvariantCulture))
        .DefaultIfEmpty(0).Max();
}