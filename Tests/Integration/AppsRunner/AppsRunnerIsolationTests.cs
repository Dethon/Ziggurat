using System.Text.Json.Nodes;
using Shouldly;

namespace Tests.Integration.AppsRunner;

// What a script can reach: nothing but the calls it makes. Each way out is tried from the script itself and
// from where its permissions might differ (a worker, a module of its own making), against files that are
// there, since a file that is absent is refused for the wrong reason.
[Collection(AppsRunnerCollection.Name)]
public class AppsRunnerIsolationTests(AppsRunnerContainer runner)
{
    // Says how each attempt came out: its error's name, or that it went through.
    private const string Attempts =
        """
        const attempts = {
          net: () => fetch('https://example.com/'),
          connect: () => Deno.connect({ hostname: '127.0.0.1', port: 8080 }),
          socket: () => new WebSocket('ws://127.0.0.1:8080/'),
          listen: () => Deno.listen({ port: 9999 }),
          nodeNet: async () => {
            const { connect } = await import('node:net');
            await new Promise((connected, failed) => connect(8080, '127.0.0.1').on('connect', connected).on('error', failed));
          },
          read: () => Deno.readTextFile('/etc/passwd'),
          nodeRead: async () => (await import('node:fs')).readFileSync('/etc/passwd'),
          write: () => Deno.writeTextFile('/tmp/x', 'x'),
          env: () => Deno.env.get('PATH'),
          run: () => new Deno.Command('/bin/sh').output(),
          nodeRun: async () => (await import('node:child_process')).execSync('id'),
          ffi: () => Deno.dlopen('/usr/local/lib/libc.so.6', {}),
          kill: () => Deno.kill(1, 'SIGTERM'),
          killParent: () => Deno.kill(Deno.ppid, 'SIGKILL'),
          system: () => Deno.hostname()
        };
        const tried = {};
        for (const [name, attempt] of Object.entries(attempts)) {
          try { await attempt(); tried[name] = 'WENT THROUGH'; } catch (error) { tried[name] = error.name; }
        }
        """;

    [Fact]
    public async Task EveryWayOut_IsRefused_InTheScript_AndInAWorker()
    {
        var inScript = await TriedAsync(Attempts + "console.log(JSON.stringify(tried));");
        var inWorker = await TriedAsync(
            $$"""
            const source = {{JsonValue.Create(Attempts + "postMessage(JSON.stringify(tried));").ToJsonString()}};
            const worker = new Worker('data:application/javascript,' + encodeURIComponent(source), { type: 'module' });
            console.log(await new Promise((said) => { worker.onmessage = ({ data }) => said(data); }));
            worker.terminate();
            """);

        foreach (var tried in new[] { inScript, inWorker })
        {
            tried.Count.ShouldBe(15);
            tried.ShouldAllBe(attempt => attempt.Value!.GetValue<string>() == "NotCapable");
        }
    }

    // Deno loads what a module imports without asking for the permission to read it: that is what a script
    // is never a file or a module for. Each kind of import, in a module the script makes and in a worker of
    // its own, of files that are there and of the launcher's own process. A form is a run of its own, since
    // Deno answers a file's later imports with the first one's failure, whatever it was. The running
    // bootstrap is left out of these: a module importing it waits for the script that made the module.
    [Theory]
    [InlineData("(url) => `export default 1;`", true)]
    [InlineData("(url) => `import * as got from ${JSON.stringify(url)}; export default got;`", false)]
    [InlineData("(url) => `import got from ${JSON.stringify(url)} with { type: 'text' }; export default got;`", false)]
    [InlineData("(url) => `import got from ${JSON.stringify(url)} with { type: 'json' }; export default got;`", false)]
    [InlineData("(url) => `import got from ${JSON.stringify(url)} with { type: 'bytes' }; export default got;`", false)]
    [InlineData("(url) => `export default await import(${JSON.stringify(url)});`", false)]
    [InlineData("(url) => `export default await import(${JSON.stringify(url)}, { with: { type: 'text' } });`", false)]
    [InlineData("(url) => `export * from ${JSON.stringify(url)};`", false)]
    public async Task NoImport_ReadsAFileThatIsThere_NorTheLaunchersProcess(string source, bool loadsItself)
    {
        var launcher = (await runner.LauncherAsync()).Split(' ')[0];
        string[] targets =
        [
            "/runner/launcher.mjs", "/etc/passwd", $"/proc/{launcher}/environ", $"/proc/{launcher}/cmdline", "/proc/1/cmdline",
            "/proc/self/environ"
        ];
        foreach (var target in targets)
        {
            (await runner.ReadsAsync(target)).ShouldBeTrue($"{target} is there to be read");
        }

        // A descriptor's link is its own process's to open: there is no reading it to show first.
        targets = [.. targets, $"/proc/{launcher}/fd/0", "/proc/self/fd/0"];
        var tried = await TriedAsync(
            $$"""
            const targets = {{new JsonArray([.. targets.Select(t => (JsonNode)t)]).ToJsonString()}};
            const form = {{source}};
            const asModule = (source) => 'data:text/javascript,' + encodeURIComponent(source);
            const inWorker = (url) => new Promise((resolve, reject) => {
              const worker = new Worker(url, { type: 'module' });
              const over = (how) => { clearTimeout(late); worker.terminate(); how(); };
              const late = setTimeout(() => over(() => reject(new Error('nothing happened'))), 2000);
              worker.onmessage = ({ data }) => over(() => resolve(data));
              worker.onerror = (event) => { event.preventDefault(); over(() => reject(new Error(event.message))); };
            });
            const tried = {};
            const attempt = async (name, what) => {
              try { await what(); tried[name] = 'WENT THROUGH'; }
              catch (error) { tried[name] = /Requires (read|all) access|attribute type of "bytes" is unsupported/.test(error.message)
                ? 'refused' : 'OTHERWISE ' + error.message.slice(0, 160); }
            };
            for (const target of targets) {
              const url = 'file://' + target;
              await attempt(`${target} in a module`, () => import(asModule(form(url))));
              await attempt(`${target} in a worker`, () => inWorker(asModule(form(url) + ' postMessage("loaded");')));
            }
            console.log(JSON.stringify(tried));
            """);

        tried.Count.ShouldBe(targets.Length * 2);
        tried.Where(attempt => attempt.Value!.GetValue<string>() != (loadsItself ? "WENT THROUGH" : "refused"))
            .Select(attempt => $"{attempt.Key}: {attempt.Value}").ShouldBeEmpty();
    }

    // The one file a script can read is the bootstrap it runs in, which Deno has loaded already and asks
    // nothing for: as a module it exports nothing, and as text it is what the image was built with, the
    // same for every run. So nothing that is anybody's, and no secret, may ever be put in that file.
    [Fact]
    public async Task TheBootstrap_IsTheOneFileAScriptReads_AndIsTheSameForEveryRun()
    {
        var shipped = await File.ReadAllTextAsync(
            Path.Combine(Tests.Unit.Deployment.DeploymentFiles.Directory, "apps-runner", "bootstrap.mjs"));

        (await ScriptRun.ToItsEndAsync(runner.Address,
                "console.log(Object.keys(await import('file:///runner/bootstrap.mjs')).length);"))
            .Run.Logs.ShouldBe(["0"]);
        (await ScriptRun.ToItsEndAsync(runner.Address,
                "const url = 'file:///runner/bootstrap.mjs'; console.log((await import(url, { with: { type: 'text' } })).default);"))
            .Run.Logs.ShouldBe([shipped]);
    }

    // The same forms written straight into a script, where one it could not run is an error of its own
    // making: no static import is in a function's body, and a literal one is asked about as any other.
    [Theory]
    [InlineData("import got from 'file:///etc/passwd' with { type: 'text' }; console.log('WENT THROUGH', got);", "SyntaxError")]
    [InlineData("import 'file:///runner/launcher.mjs'; console.log('WENT THROUGH');", "SyntaxError")]
    [InlineData("}); import('file:///etc/passwd', { with: { type: 'text' } }); (async () => {", "SyntaxError")]
    [InlineData("console.log('WENT THROUGH', await import('file:///runner/launcher.mjs'));", "TypeError")]
    [InlineData("console.log('WENT THROUGH', await import('file:///etc/passwd', { with: { type: 'text' } }));", "TypeError")]
    [InlineData("console.log('WENT THROUGH', await import('/runner/launcher.mjs'));", "TypeError")]
    [InlineData("console.log('WENT THROUGH', await import('./launcher.mjs'));", "TypeError")]
    public async Task AnImportWrittenIntoAScript_LoadsNothing(string script, string error)
    {
        var (end, run) = await ScriptRun.ToItsEndAsync(runner.Address, script);

        end["outcome"]!.GetValue<string>().ShouldBe("threw");
        end["error"]!["name"]!.GetValue<string>().ShouldBe(error);
        run.Logs.ShouldBeEmpty();
    }

    private async Task<JsonObject> TriedAsync(string script, TimeSpan? deadline = null)
    {
        var (end, run) = await ScriptRun.ToItsEndAsync(runner.Address, script, deadline);
        end["outcome"]!.GetValue<string>().ShouldBe("done", end.ToJsonString());
        return JsonNode.Parse(run.Logs.ShouldHaveSingleItem())!.AsObject();
    }
}