using System.Globalization;
using Shouldly;
using Xunit.Abstractions;

namespace Tests.Integration.AppsRunner;

// The gate the runner stands on: a script may take all the memory it can, by every way Deno's heap limit
// does not cover as well as the one it does, and neither the launcher nor the script straight after it
// notices. What each half of the launcher's answer is for was measured here (launcher.mjs, SCRIPT), and
// each failure it answers is rare: a few rounds in a thousand. These rounds keep the arrangement honest;
// ticket 01 of .scratch/app-notifications records the thousands behind it, to be run again on any change
// to it or to Deno. One script runs at a time because the kernel, with four at once, now and then ended an
// ordinary one too.
[Collection(AppsRunnerCollection.Name)]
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
    [InlineData(nameof(TypedArrays), TypedArrays, 10, 128, true)]
    [InlineData(nameof(Wasm), Wasm, 10, 128, true)]
    [InlineData(nameof(Workers), Workers, 10, 40, true)]
    [InlineData(nameof(WorkerFlood), WorkerFlood, 10, 20, true)]
    public async Task AScriptExhaustingMemory_IsEnded_AndTheScriptStraightAfterItNeverNotices(
        string kind, string hog, int rounds, int atLeast, bool byTheKernel)
    {
        var launcher = await runner.LauncherAsync();
        foreach (var round in Enumerable.Range(1, rounds))
        {
            var killedBefore = await runner.KilledForMemoryAsync();
            var (hogsEnd, hogsRun) = await ScriptRun.ToItsEndAsync(runner.Address, hog, TimeSpan.FromSeconds(25));
            var (end, run) = await ScriptRun.ToItsEndAsync(runner.Address, Ordinary);
            var killed = await runner.KilledForMemoryAsync() - killedBefore;

            var held = Held(hogsRun);
            output.WriteLine($"{kind} round {round}: held {held}, ended {hogsEnd["outcome"]}, kernel kills {killed}");
            hogsEnd["outcome"]!.GetValue<string>().ShouldBe("memory", $"round {round}");
            held.ShouldBeGreaterThanOrEqualTo(atLeast, "the memory was really taken");
            killed.ShouldBe(byTheKernel ? 1 : 0, "the kernel ends what the heap limit does not cover, and only that");
            end["outcome"]!.GetValue<string>().ShouldBe("done", $"the script straight after, round {round}");
            run.Logs.ShouldBe([$"sum {20 * 1024 * 1024 * 3 + 4}"]);
        }

        (await runner.LauncherAsync()).ShouldBe(launcher, "the same launcher ran every script");
    }

    private static int Held(ScriptRun run) => run.Logs
        .Where(log => log.StartsWith("holds ", StringComparison.Ordinal))
        .Select(log => int.Parse(log["holds ".Length..], CultureInfo.InvariantCulture))
        .DefaultIfEmpty(0).Max();
}