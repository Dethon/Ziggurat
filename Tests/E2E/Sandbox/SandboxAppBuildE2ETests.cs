using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Domain.DTOs.Channel;
using Domain.DTOs.FileSystem;
using Domain.Tools.FileSystem.Bridge;
using Infrastructure.Agents;
using Infrastructure.Agents.Mcp;
using McpServerApps.Store;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Shouldly;
using Tests.E2E.Fixtures;
using Tests.Integration.Fixtures;
using Tests.Unit.Domain.Tools.FileSystem.Bridge;
using Tests.Unit.McpServerApps;

namespace Tests.E2E.Sandbox;

// An npm app's build output reaching /apps the way an agent with a sandbox sends it: a command copies
// what the build left in the home into the app, over the real image's FUSE daemon and the bridge, onto
// the apps server mounted as the agent holds it — discovered over MCP, its operations what the server
// published, every call signed for the person whose turn ran the command. Nothing here is new
// mechanism; what this holds is that the mount's declared operations, its refusals and its publish
// carry a build's bytes, text and binary alike, unchanged from the home to what the app serves.
[Trait("Category", "E2E")]
[Collection(SandboxE2EToolsCollection.Name)]
public class SandboxAppBuildE2ETests(SandboxE2EFixture fixture) : IAsyncLifetime
{
    private const string Slug = "glucose";

    // An npm project's manifest names its build output as what the app serves.
    private const string Manifest =
        """{"name":"Glucose today","accentColor":"#e9601f","description":"My glucose today.","reads":["/sugary"],"root":"dist"}""";

    // What a build leaves in dist/: pages, script and style the app's own (only local files, so publish
    // has no outside code to refuse), and the binary assets a bundler copies beside them. The script is
    // text with CRLF endings, characters outside ASCII and no final newline — text crosses the bridge
    // as a string, which is where a byte could change. The image is a few hundred kilobytes, as a
    // real one is: the bridge hands the mount each file whole, in one blob write.
    private static readonly IReadOnlyDictionary<string, byte[]> _dist = new Dictionary<string, byte[]>
    {
        ["index.html"] = Encoding.UTF8.GetBytes(
            "<!doctype html>\n<html lang=\"es\">\n<head><meta charset=\"utf-8\"><link rel=\"stylesheet\" href=\"assets/style.css\"></head>\n"
            + "<body><h1>Glucosa de hoy</h1><img src=\"assets/logo.png\" alt=\"\"><script type=\"module\" src=\"assets/app.js\"></script></body>\n</html>\n"),
        ["assets/app.js"] = Encoding.UTF8.GetBytes(
            "const title = 'Glucosa — día';\r\nconst wasm = await WebAssembly.instantiateStreaming(fetch('./curve.wasm'));\r\n"
            + "document.title = title + ' ✓';"),
        ["assets/style.css"] = Encoding.UTF8.GetBytes(
            "@font-face { font-family: Body; src: url(body.woff2) format('woff2'); }\nbody { font-family: Body, sans-serif; }\n"),
        ["assets/body.woff2"] = Binary("wOF2"u8, 20_000, seed: 1),
        ["assets/logo.png"] = Binary([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A], 300_000, seed: 2),
        ["assets/curve.wasm"] = Binary([0x00, 0x61, 0x73, 0x6D, 0x01, 0x00, 0x00, 0x00], 9_000, seed: 3)
    };

    // The dependency tree an npm install leaves beside the build: a package's text and a native binary,
    // which reach the mount by the two different writes the bridge has.
    private static readonly IReadOnlyDictionary<string, byte[]> _nodeModules = new Dictionary<string, byte[]>
    {
        ["node_modules/left-pad/index.js"] = "module.exports = s => s;\n"u8.ToArray(),
        ["node_modules/@esbuild/linux-x64/bin/esbuild"] = Binary("\u007fELF"u8, 4_000, seed: 4)
    };

    // The project's own files, which the repository keeps beside its build: its .gitignore names the
    // build output, as an npm project's does.
    private static readonly IReadOnlyDictionary<string, byte[]> _project = new Dictionary<string, byte[]>
    {
        [".gitignore"] = "node_modules/\ndist/\n"u8.ToArray(),
        ["package.json"] = """{"name":"glucose","private":true,"scripts":{"build":"vite build"}}"""u8.ToArray()
    };

    private const string Main = "document.title = 'uno';\n";

    // An image's bytes with a NUL and a byte past ASCII, so the binary write is what carries it.
    private static readonly byte[] _logo = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0xFF, 0x7F, 0x00];

    // An npm project as the app holds it: its page at the root as a bundler's is, a .gitignore naming the
    // build, a static file the build copies unchanged, and a build script (plain node, as a bundler is)
    // that generates a file its .gitignore names as a codegen step does, empties dist/ and names its
    // bundle after what it holds, so a rebuild of changed source names it anew.
    private static readonly IReadOnlyDictionary<string, string> _source = new Dictionary<string, string>
    {
        ["package.json"] = """{"name":"glucose","version":"1.0.0","private":true,"scripts":{"build":"node build.js","test":"node test.js"}}""",
        // A test as a runner leaves it: a report where the .gitignore says, and a snapshot that is source.
        ["test.js"] =
            "const fs = require('node:fs');\n"
            + "const main = fs.readFileSync('src/main.js', 'utf8');\n"
            + "if (main.includes('falla')) { console.error('the title is wrong'); process.exit(1); }\n"
            + "fs.mkdirSync('coverage', { recursive: true });\n"
            + "fs.writeFileSync('coverage/report.txt', 'covered\\n');\n"
            + "fs.mkdirSync('snapshots', { recursive: true });\n"
            + "fs.writeFileSync('snapshots/main.snap', main);\n",
        ["build.js"] =
            "const fs = require('node:fs'), crypto = require('node:crypto');\n"
            + "fs.writeFileSync('src/generated.js', '// generated by the build\\n');\n"
            + "const main = fs.readFileSync('src/main.js', 'utf8');\n"
            + "if (main.includes('broken')) throw new Error('the build is broken');\n"
            + "const bundle = `index-${crypto.createHash('sha1').update(main).digest('hex').slice(0, 8)}.js`;\n"
            + "fs.rmSync('dist', { recursive: true, force: true });\n"
            + "fs.mkdirSync('dist/assets', { recursive: true });\n"
            + "fs.cpSync('public', 'dist', { recursive: true });\n"
            + "fs.writeFileSync(`dist/assets/${bundle}`, main);\n"
            + "fs.writeFileSync('dist/index.html', `<!doctype html>\\n<script type=\"module\" src=\"assets/${bundle}\"></script>\\n`);\n"
            + $"fs.writeFileSync('dist/assets/logo.png', Buffer.from('{Convert.ToHexStringLower(_logo)}', 'hex'));\n",
        ["index.html"] = "<!doctype html>\n<script type=\"module\" src=\"/src/main.js\"></script>\n",
        ["vite.config.js"] = "export default {};\n",
        [".gitignore"] = "node_modules/\ndist/\ncoverage/\nsrc/generated.js\n",
        ["src/main.js"] = Main,
        ["src/lib/util.js"] = "export const unused = 1;\n",
        ["public/robots.txt"] = "User-agent: *\n",
        ["checks/title.js"] = "return document.title;\n"
    };

    private readonly string _build = $"build-{Guid.NewGuid():N}";

    // The conversation whose turns run the commands, its workspace new to every test.
    private readonly ConversationContext _turn = AppsServer.TurnOf(AppsServer.Her) with { ConversationId = $"build-{Guid.NewGuid():N}" };

    // Where the command finds the build: the home, which is the mount's workspace and not its root.
    private string InTheContainer => $"{SandboxE2EFixture.ContainerWorkspace}/{_build}";
    private AppsServer? _apps;
    private McpClient? _appsClient;
    private string _id = "";

    public async Task InitializeAsync()
    {
        if (!fixture.Available)
        {
            return;
        }

        _apps = await AppsServer.StartAsync();
        _appsClient = await McpClient.CreateAsync(McpTestSecret.Transport(_apps.Endpoint));
        var created = await _apps.CreateAsync(AppsServer.Her, $"/{Slug}/app.json", Manifest);
        _id = AppsServer.IdIn(created["note"]?.GetValue<string>() ?? throw new InvalidOperationException(created.ToJsonString()));
    }

    public async Task DisposeAsync()
    {
        if (_appsClient is not null)
        {
            await _appsClient.DisposeAsync();
        }

        if (_apps is not null)
        {
            await _apps.DisposeAsync();
        }

        // The build, and what npm keeps in the home beside it.
        foreach (var left in new[] { _build, ".npm", ".npm-global" }.Select(name => Path.Combine(fixture.WorkspaceOnHost, name))
                     .Where(Directory.Exists))
        {
            Directory.Delete(left, recursive: true);
        }
    }

    [SkippableFact]
    public async Task CopyingTheProjectWithItsNodeModules_RefusesEveryDependencyAndStoresNoneOfIt()
    {
        Skip.IfNot(fixture.Available, "Docker is not available");
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        LeaveInTheHome(_dist.ToDictionary(f => $"dist/{f.Key}", f => f.Value).Concat(_nodeModules).Concat(_project)
            .ToDictionary());
        var call = await MintAsync(cts.Token);

        await ExecAsync($"cp -r {InTheContainer}/. /apps/{Slug}/", call, cts.Token);

        var refused = call.Changes.Where(c => c.Path.Contains("/node_modules/", StringComparison.Ordinal)).ToList();
        refused.Select(c => c.Path).ShouldBe(_nodeModules.Keys.Select(path => $"/apps/{Slug}/{path}"), ignoreOrder: true,
            customMessage: Described(call));
        refused.ShouldAllBe(c => c.Status == "refused" && c.Error!["errorCode"]!.GetValue<string>() == "permission_denied",
            Described(call));
        call.Changes.Except(refused).ShouldAllBe(c => c.Status == "applied", Described(call));
        Directory.Exists(Path.Combine(WorkTree(), "node_modules")).ShouldBeFalse("nothing of the dependency tree is kept");
        (await _apps!.GlobAsync(AppsServer.Her, "**/*", $"/{Slug}")).ShouldNotContain(e => e.Contains("node_modules"));
    }

    [SkippableFact]
    public async Task PublishingAfterTheCopy_ServesTheCopiedTreeFromDist()
    {
        Skip.IfNot(fixture.Available, "Docker is not available");
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        LeaveInTheHome(_dist.ToDictionary(f => $"dist/{f.Key}", f => f.Value).Concat(_project).ToDictionary());
        var call = await MintAsync(cts.Token);
        await ExecAsync($"cp -r {InTheContainer}/. /apps/{Slug}/", call, cts.Token);
        call.Changes.ShouldAllBe(c => c.Status == "applied", Described(call));

        // A bare action skips the sandbox: the agent hands ./publish to the mount itself.
        var published = await _apps!.ExecAsync(AppsServer.Her, $"/{Slug}", "./publish");

        published["exitCode"]!.GetValue<int>().ShouldBe(0, published.ToJsonString());
        var app = (await _apps.Store.FindAsync(_id, cts.Token)).ShouldNotBeNull();
        var served = app.PublishedCommit.ShouldNotBeNull();
        foreach (var (path, bytes) in _dist)
        {
            (await _apps.Store.Repository(app).EntryAsync(served, $"dist/{path}", cts.Token))
                .ShouldBeOfType<CommittedEntry.File>($"dist/{path} is in the served commit").Bytes.ShouldBe(bytes);
        }

        var host = _apps.Published(Slug, _id);
        var session = _apps.SessionFor(AppsServer.Her, host);
        foreach (var (path, bytes) in _dist.Where(f => f.Key != "index.html"))
        {
            var response = await _apps.GetAsync(host, $"/{path}", session);
            response.StatusCode.ShouldBe(HttpStatusCode.OK, path);
            (await response.Content.ReadAsByteArrayAsync(cts.Token)).ShouldBe(bytes, path);
        }

        // The page is served with the origin's own tags put in, so it is held to what it says.
        var page = await _apps.GetAsync(host, "/", session, navigate: true);
        page.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await page.Content.ReadAsStringAsync(cts.Token)).ShouldContain("<h1>Glucosa de hoy</h1>");
    }

    // The build as the skill teaches it, run as taught: the app's project is in /apps, where it is edited;
    // app-build remakes its conversation's copy, in the workspace, from it, installs and builds there as the command's
    // user (with what the image ships and nothing from the registry) and brings back the build, and the
    // lockfile as a file the command changed. What the .gitignore names stays in the copy. The app's
    // root also lists the server's own actions, which cannot be read: a copy that does not leave them
    // out ends in rsync's exit 23, or cp's 1. The mount dates every file 1970, so the copy compares
    // contents, never times.
    [SkippableFact]
    public async Task TheTaughtBuild_RemakesTheCopyFromTheApp_BuildsItInTheHome_AndBringsBackItsBuildAndLockfileAlone()
    {
        Skip.IfNot(fixture.Available, "Docker is not available");
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        await WriteTheProjectAsync();

        var (result, call) = await BuildAsync(cts.Token);

        ExitCode(result).ShouldBe(0, result.ToString());
        result.GetProperty("stderr").GetString()!.ShouldNotContain("rsync", Case.Sensitive, result.ToString());
        Stdout(result).ShouldEndWith($"app-build: built /apps/{Slug}/dist from the app's source, in /workspace/apps/{Slug}\n");
        var copy = await CopyAsync(cts.Token);
        copy.Keys.ShouldBe([.. _source.Keys, "app.json", "src/generated.js"], ignoreOrder: true);
        _source.Where(f => copy[f.Key] != f.Value).Select(f => f.Key).ShouldBeEmpty("every file of the copy is the app's");
        Changes(call).ShouldBe(
            Built(Main).Append("package-lock.json").Select(path => ($"/apps/{Slug}/{path}", "create", "applied")),
            ignoreOrder: true, customMessage: Described(call));
        File.ReadAllBytes(Path.Combine(WorkTree(), "dist", "assets", "logo.png")).ShouldBe(_logo);
        File.ReadAllText(Path.Combine(WorkTree(), "dist", "assets", Bundle(Main))).ShouldBe(Main);
    }

    // The next build after the app changed: an edit of the same length arrives though no date moved, a
    // file the app no longer has leaves the copy, what the copy alone holds stays (the dependencies and
    // what the .gitignore names), and of the app's dist only what the build changed is written: the
    // bundle a rebuild names anew replaces the last, which a publish would otherwise commit beside it.
    [SkippableFact]
    public async Task TheTaughtBuildRunAgain_FollowsTheAppsEdits_KeepsWhatIsTheCopysOwn_AndWritesOnlyWhatTheBuildChanged()
    {
        Skip.IfNot(fixture.Available, "Docker is not available");
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        await WriteTheProjectAsync();
        await BuildAsync(cts.Token);
        const string edited = "document.title = 'dos';\n";
        edited.Length.ShouldBe(Main.Length);
        await _apps!.CreateAsync(AppsServer.Her, $"/{Slug}/src/main.js", edited, overwrite: true);
        await ExecAsync($"rm /apps/{Slug}/src/lib/util.js", await MintAsync(cts.Token), cts.Token);
        await InTheCopyAsync("mkdir -p node_modules/.cache coverage && touch node_modules/.cache/kept coverage/kept", cts.Token);

        var (result, call) = await BuildAsync(cts.Token);

        ExitCode(result).ShouldBe(0, result.ToString());
        var copy = await CopyAsync(cts.Token);
        copy["src/main.js"].ShouldBe(edited);
        copy.Keys.ShouldBe(
            [.. _source.Keys.Where(path => path != "src/lib/util.js"), "app.json", "src/generated.js", "coverage/kept"],
            ignoreOrder: true);
        await InTheCopyAsync("test -f node_modules/.cache/kept", cts.Token);
        Changes(call).ShouldBe(
            [
                ($"/apps/{Slug}/dist/assets/{Bundle(Main)}", "delete", "applied"),
                ($"/apps/{Slug}/dist/assets/{Bundle(edited)}", "create", "applied"),
                ($"/apps/{Slug}/dist/index.html", "write", "applied")
            ],
            ignoreOrder: true, customMessage: Described(call));
        Directory.EnumerateFiles(Path.Combine(WorkTree(), "dist"), "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(WorkTree(), f).Replace('\\', '/'))
            .ShouldBe(Built(edited), ignoreOrder: true);
    }

    // A test run where the dependencies are: app-run remakes the copy and runs the command there, and
    // its exit code is the command's. What the test wrote that is source (a snapshot) is copied back to
    // the app, since right after the remaking nothing else differed; its report, which the .gitignore
    // names, stays. A fix made in the app is what the next run tests.
    [SkippableFact]
    public async Task ATestRunInTheCopy_AnswersAsTheCommandDoes_CopiesBackTheSourceItWrote_AndFollowsAFixMadeInTheApp()
    {
        Skip.IfNot(fixture.Available, "Docker is not available");
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        await WriteTheProjectAsync();
        await _apps!.CreateAsync(AppsServer.Her, $"/{Slug}/src/main.js", "document.title = 'falla';\n", overwrite: true);

        var (failed, nothing) = await RunAsync("npm test", cts.Token);
        await _apps.CreateAsync(AppsServer.Her, $"/{Slug}/src/main.js", Main, overwrite: true);
        var (passed, call) = await RunAsync("npm test", cts.Token);

        ExitCode(failed).ShouldBe(1, failed.ToString());
        failed.GetProperty("stderr").GetString()!.ShouldContain("the title is wrong");
        nothing.Changes.ShouldBeEmpty(Described(nothing));
        ExitCode(passed).ShouldBe(0, passed.ToString());
        Changes(call).ShouldBe([($"/apps/{Slug}/snapshots/main.snap", "create", "applied")], customMessage: Described(call));
        File.ReadAllText(Path.Combine(WorkTree(), "snapshots", "main.snap")).ShouldBe(Main);
        (await CopyAsync(cts.Token)).Keys.ShouldContain("coverage/report.txt", "the report is the copy's own");
    }

    // A command that removes a file of the app's in the copy removes it from the app.
    [SkippableFact]
    public async Task AFileACommandRemovesInTheCopy_LeavesTheAppToo()
    {
        Skip.IfNot(fixture.Available, "Docker is not available");
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        await WriteTheProjectAsync();

        var (result, call) = await RunAsync("rm src/lib/util.js", cts.Token);

        ExitCode(result).ShouldBe(0, result.ToString());
        Changes(call).ShouldBe([($"/apps/{Slug}/src/lib/util.js", "delete", "applied")], customMessage: Described(call));
        File.Exists(Path.Combine(WorkTree(), "src", "lib", "util.js")).ShouldBeFalse();
    }

    // What the app refuses of what a command changed is not counted as copied back: the run says so and
    // ends 1, the file stays changed in the copy, and the next run names it instead of remaking over it.
    // A name at an app's root that is the server's is one the mount refuses.
    [SkippableFact]
    public async Task AFileTheAppRefusesOfWhatACommandChanged_StaysInTheCopy_AndIsNamedAtTheNextRun()
    {
        Skip.IfNot(fixture.Available, "Docker is not available");
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        await WriteTheProjectAsync();

        var (refused, call) = await RunAsync("bash -c 'echo mine > errors'", cts.Token);
        var (next, _) = await RunAsync("true", cts.Token);

        ExitCode(refused).ShouldBe(1, refused.ToString());
        refused.GetProperty("stderr").GetString()!.ShouldContain("app-run: the app refused some of what the command changed");
        Changes(call).ShouldBe([($"/apps/{Slug}/errors", "create", "refused")], customMessage: Described(call));
        ExitCode(next).ShouldBe(3, next.ToString());
        next.GetProperty("stderr").GetString()!.ShouldContain("  errors\n");
        (await CopyAsync(cts.Token))["errors"].ShouldBe("mine\n");
    }

    // A fix made by hand where the test ran: in the copy, which the next run would remake from the app,
    // losing it, and whose build brought back by hand would be published from source the app does not
    // hold. The run stops before it touches anything and names what changed in the copy; the command it
    // prints carries the files into the app, and then it builds from them.
    [SkippableFact]
    public async Task AFileChangedInTheCopyByHand_StopsTheNextRun_WhichNamesIt_LosesNothing_AndBuildsOnceTheAppHoldsIt()
    {
        Skip.IfNot(fixture.Available, "Docker is not available");
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        await WriteTheProjectAsync();
        await BuildAsync(cts.Token);
        const string fix = "document.title = 'arreglado';\n";
        await InTheCopyAsync("echo \"document.title = 'arreglado';\" > src/main.js && echo 'export const added = 1;' > src/added.js", cts.Token);

        var (stopped, untouched) = await BuildAsync(cts.Token);

        ExitCode(stopped).ShouldBe(3, stopped.ToString());
        var said = stopped.GetProperty("stderr").GetString()!;
        said.ShouldContain("  src/main.js\n");
        said.ShouldContain("  src/added.js\n");
        untouched.Changes.ShouldBeEmpty(Described(untouched));
        var copy = await CopyAsync(cts.Token);
        copy["src/main.js"].ShouldBe(fix);
        copy.Keys.ShouldContain("src/added.js");
        File.ReadAllText(Path.Combine(WorkTree(), "src", "main.js")).ShouldBe(Main);

        var carry = said.Split('\n').Single(line => line.StartsWith("  cd ", StringComparison.Ordinal)).Trim();
        var carried = await MintAsync(cts.Token);
        await ExecAsync(carry, carried, cts.Token);
        var (result, _) = await BuildAsync(cts.Token);

        Changes(carried).ShouldBe(
            [($"/apps/{Slug}/src/added.js", "create", "applied"), ($"/apps/{Slug}/src/main.js", "write", "applied")],
            ignoreOrder: true, customMessage: Described(carried));
        ExitCode(result).ShouldBe(0, result.ToString());
        File.ReadAllText(Path.Combine(WorkTree(), "src", "main.js")).ShouldBe(fix);
        File.ReadAllText(Path.Combine(WorkTree(), "dist", "assets", Bundle(fix))).ShouldBe(fix);
    }

    // Two conversations at one published app, each building what it changed: at once, and neither's source nor build in the
    // other's. Once one has published, the other's update takes its source in and leaves the build to be made again.
    [SkippableFact]
    public async Task TwoConversationsBuildingOneApp_EachBuildTheirOwn_AndTheSecondBuildsBoth()
    {
        Skip.IfNot(fixture.Available, "Docker is not available");
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        await WriteTheProjectAsync();
        await BuildAsync(cts.Token);
        await _apps!.ExecAsync(AppsServer.Her, $"/{Slug}", "./publish");
        var one = _apps.Conversation(AppsServer.Her, $"one-{Guid.NewGuid():N}");
        var other = _apps.Conversation(AppsServer.Her, $"other-{Guid.NewGuid():N}");
        const string ones = "document.title = 'one';\n";
        await one.WriteAsync($"/{Slug}/src/main.js", ones);
        await other.WriteAsync($"/{Slug}/public/other.txt", "other");

        var built = await Task.WhenAll(BuildAsync(cts.Token, one.Turn), BuildAsync(cts.Token, other.Turn));
        var (onesCopy, othersCopy) = (await CopyAsync(cts.Token, one.Turn), await CopyAsync(cts.Token, other.Turn));
        await one.RunAsync(Slug, "./publish");
        var updated = await other.RunAsync(Slug, "./update");
        var (again, call) = await BuildAsync(cts.Token, other.Turn);
        await other.RunAsync(Slug, "./publish");

        built.ShouldAllBe(build => ExitCode(build.Result) == 0);
        (onesCopy["src/main.js"], onesCopy.ContainsKey("public/other.txt")).ShouldBe((ones, false));
        (othersCopy["src/main.js"], othersCopy.ContainsKey("public/other.txt")).ShouldBe((Main, true));
        updated.ShouldContain("dist/ is built");
        ExitCode(again).ShouldBe(0, again.ToString());
        call.Changes.ShouldAllBe(change => change.Path.StartsWith($"/apps/{Slug}/dist/"), Described(call));
        (await one.ReadAsync($"/{Slug}/dist/assets/{Bundle(ones)}")).ShouldBe(ones);
        (await one.ReadAsync($"/{Slug}/dist/other.txt")).ShouldBe("other");
    }

    // A build that fails brings no build back: only the lockfile its install wrote before it failed, as
    // any file a command changed. What it left in the copy does not stop the next build.
    [SkippableFact]
    public async Task ABuildThatFails_BringsNoBuildBack_AndTheNextBuildIsNotStoppedByWhatItLeft()
    {
        Skip.IfNot(fixture.Available, "Docker is not available");
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        await WriteTheProjectAsync();
        await _apps!.CreateAsync(AppsServer.Her, $"/{Slug}/src/main.js", "broken\n", overwrite: true);

        var (failed, call) = await BuildAsync(cts.Token);
        await _apps.CreateAsync(AppsServer.Her, $"/{Slug}/src/main.js", Main, overwrite: true);
        var (result, _) = await BuildAsync(cts.Token);

        ExitCode(failed).ShouldBe(1, failed.ToString());
        failed.GetProperty("stderr").GetString()!.ShouldContain("app-build: the build failed, so no build was brought back");
        Changes(call).ShouldBe([($"/apps/{Slug}/package-lock.json", "create", "applied")], customMessage: Described(call));
        ExitCode(result).ShouldBe(0, result.ToString());
        File.ReadAllText(Path.Combine(WorkTree(), "dist", "assets", Bundle(Main))).ShouldBe(Main);
    }

    // A build that is not npm's: the words after the slug run in the copy in place of the install and
    // the build script, and what they leave in the root comes back the same way.
    [SkippableFact]
    public async Task ABuildCommandGivenAfterTheSlug_RunsInPlaceOfNpms()
    {
        Skip.IfNot(fixture.Available, "Docker is not available");
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        await WriteTheProjectAsync();
        var call = await MintAsync(cts.Token);

        var result = await ExecAsync($"{TaughtBuild.BuildOf(Slug)} node build.js", call, cts.Token);

        ExitCode(result).ShouldBe(0, result.ToString());
        Changes(call).ShouldBe(
            Built(Main).Select(path => ($"/apps/{Slug}/{path}", "create", "applied")),
            ignoreOrder: true, customMessage: Described(call));
        await InTheCopyAsync("test ! -e package-lock.json", cts.Token);
    }

    // An app served from its own directory has no build to bring back: the build says what to name and
    // copies nothing, while a command still runs in its copy.
    [SkippableFact]
    public async Task AnAppServedFromItsOwnDirectory_IsNotBuilt_AndIsToldToNameItsRoot_ButRunsCommandsInItsCopy()
    {
        Skip.IfNot(fixture.Available, "Docker is not available");
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        const string manifest = """{"name":"Plain","accentColor":"#e9601f","description":"Static files."}""";
        await _apps!.CreateAsync(AppsServer.Her, "/plain/app.json", manifest);

        var built = await ExecAsync(TaughtBuild.BuildOf("plain"), await MintAsync(cts.Token), cts.Token);
        var copied = Stdout(await ExecAsync("test -e ~/apps/plain && echo copied || echo none", null, cts.Token));
        var ran = await ExecAsync(TaughtBuild.RunIn("plain", "cat app.json"), await MintAsync(cts.Token), cts.Token);

        ExitCode(built).ShouldBe(2, built.ToString());
        built.GetProperty("stderr").GetString()!.ShouldContain("\"root\": \"dist\"");
        copied.ShouldBe("none\n", "a refused build copies nothing");
        ExitCode(ran).ShouldBe(0, ran.ToString());
        Stdout(ran).ShouldBe(manifest);
    }

    // npm's defaults put its global prefix in /usr/local, which a command's user cannot write: the image
    // moves it to the command's home, its conversation's workspace (the cache stays in the home every
    // conversation shares), and puts its bin on a login shell's PATH, so a
    // tool installed globally runs by name in a later command.
    [SkippableFact]
    public async Task InstallingAToolGlobally_LandsInTheHomeAndRunsByNameInTheNextCommand()
    {
        Skip.IfNot(fixture.Available, "Docker is not available");
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        LeaveInTheHome(new Dictionary<string, byte[]>
        {
            ["tool/package.json"] = """{"name":"greet-tool","version":"1.0.0","bin":{"greet":"greet.js"}}"""u8.ToArray(),
            ["tool/greet.js"] = "#!/usr/bin/env node\nconsole.log('hello from greet');\n"u8.ToArray()
        });
        var call = await MintAsync(cts.Token);

        var installed = await ExecAsync(
            $"npm config get prefix; npm config get cache; npm install -g --no-audit --no-fund --loglevel=error {InTheContainer}/tool >/dev/null && echo installed",
            call, cts.Token);
        var ran = await ExecAsync("greet", call, cts.Token);

        Stdout(installed).ShouldBe(
            $"/workspace/.npm-global\n{SandboxE2EFixture.ContainerWorkspace}/.npm\ninstalled\n",
            installed.ToString());
        Stdout(ran).ShouldBe("hello from greet\n", ran.ToString());
    }

    // The Node the image pins (McpServerSandbox/Dockerfile's NODE_VERSION), with its npm and corepack, as
    // the command's user sees them: a version bump is a decision, so drift reddens here. Corepack's pnpm
    // and yarn shims are enabled already (enabling writes beside node, which the user cannot). The install
    // is root's, so the command user cannot change what every later command runs.
    [SkippableFact]
    public async Task TheImage_CarriesThePinnedNodeWithNpmAndCorepack_WhichTheCommandUserCannotChange()
    {
        Skip.IfNot(fixture.Available, "Docker is not available");
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var call = await MintAsync(cts.Token);

        var result = await ExecAsync(
            "node --version; npm --version; corepack --version; command -v pnpm yarn; "
            + "for path in $(dirname \"$(command -v node)\") /usr/local/lib/node_modules /usr/local/lib/node_modules/npm; do "
            + "test -w \"$path\" && echo \"writable: $path\"; done; echo checked",
            call, cts.Token);

        Stdout(result).ShouldBe("v24.22.3\n11.19.1\n0.36.0\n/usr/local/bin/pnpm\n/usr/local/bin/yarn\nchecked\n", result.ToString());
    }

    private async Task WriteTheProjectAsync()
    {
        foreach (var (path, text) in _source)
        {
            await _apps!.CreateAsync(AppsServer.Her, $"/{Slug}/{path}", text);
        }
    }

    private async Task<(JsonElement Result, VfsCall Call)> BuildAsync(CancellationToken ct, ConversationContext? turn = null)
    {
        var call = await MintAsync(ct, turn);
        return (await ExecAsync(TaughtBuild.BuildOf(Slug), call, ct, turn), call);
    }

    private async Task<(JsonElement Result, VfsCall Call)> RunAsync(string command, CancellationToken ct)
    {
        var call = await MintAsync(ct);
        return (await ExecAsync(TaughtBuild.RunIn(Slug, command), call, ct), call);
    }

    private static int ExitCode(JsonElement result) => result.GetProperty("exitCode").GetInt32();

    // The copy app-build makes, in its conversation's workspace, which only that conversation's commands enter: its files
    // but for its repository, its dependencies, its build and the lockfile an install wrote.
    private async Task<IReadOnlyDictionary<string, string>> CopyAsync(CancellationToken ct, ConversationContext? turn = null)
    {
        const string read =
            """
            node -e "
              const fs = require('node:fs'), path = require('node:path'), held = {};
              const walk = d => fs.readdirSync(d, { withFileTypes: true }).filter(e => !['.git', 'node_modules', 'dist', 'package-lock.json'].includes(e.name))
                .forEach(e => e.isDirectory() ? walk(path.join(d, e.name)) : held[path.join(d, e.name)] = fs.readFileSync(path.join(d, e.name), 'utf8'));
              walk('.');
              console.log(JSON.stringify(held));"
            """;
        return JsonSerializer.Deserialize<Dictionary<string, string>>(await InTheCopyAsync(read, ct, turn))!;
    }

    private async Task<string> InTheCopyAsync(string command, CancellationToken ct, ConversationContext? turn = null)
    {
        var ran = await ExecAsync($"cd ~/apps/{Slug} && {command}", null, ct, turn);
        ExitCode(ran).ShouldBe(0, ran.ToString());
        return Stdout(ran);
    }

    // What the build script leaves in dist/ for this source, by its path in the app.
    private static IReadOnlyList<string> Built(string main) =>
        ["dist/index.html", $"dist/assets/{Bundle(main)}", "dist/assets/logo.png", "dist/robots.txt"];

    private static string Bundle(string main) =>
        $"index-{Convert.ToHexStringLower(System.Security.Cryptography.SHA1.HashData(Encoding.UTF8.GetBytes(main)))[..8]}.js";

    // The build as it stands in the home when the command that copies it runs.
    private void LeaveInTheHome(IReadOnlyDictionary<string, byte[]> files)
    {
        foreach (var (path, bytes) in files)
        {
            var full = Path.Combine(fixture.WorkspaceOnHost, _build, path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllBytes(full, bytes);
        }
    }

    // The session's mounts as discovery builds them from the apps server, and a call acting for the
    // person whose turn ran the command: the apps server refuses a call for nobody.
    private async Task<VfsCall> MintAsync(CancellationToken ct, ConversationContext? turn = null)
    {
        var registry = new VirtualFileSystemRegistry();
        (await Discovery.MountAsync(registry, _appsClient!)).ShouldBeEmpty();
        var call = fixture.Bridge.Mint(registry, BridgeFixtures.Everything, null, turn ?? _turn);
        call.ServedNames.ShouldBe(["apps"]);
        return call;
    }

    private string WorkTree() => Path.Combine(_apps!.Settings.StoragePath, AppsServer.Her.TenantId, _id, "tree");

    private static byte[] Binary(ReadOnlySpan<byte> magic, int length, int seed)
    {
        var bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        magic.CopyTo(bytes);
        // A NUL past the magic, so the file is binary however the random bytes fell.
        bytes[magic.Length] = 0;
        return bytes;
    }

    private static IReadOnlyList<(string, string, string)> Changes(VfsCall call) =>
        [.. call.Changes.Select(c => (c.Path, c.Operation, c.Status))];

    private static string Described(VfsCall call) =>
        string.Join("\n", call.Changes.Select(c => $"{c.Operation} {c.Path} {c.Status} {c.Error?.ToJsonString()}"));

    private static string Stdout(JsonElement result) =>
        result.TryGetProperty("stdout", out var stdout) ? stdout.GetString()! : result.ToString();

    // call: what reaches the mounts, none for a command on the workspace alone.
    private async Task<JsonElement> ExecAsync(string command, VfsCall? call, CancellationToken ct, ConversationContext? turn = null)
    {
        await using var client = await fixture.ConnectAsync(ct, turn ?? _turn);
        var result = await client.CallToolAsync(new CallToolRequestParams
        {
            Name = "fs_exec",
            Arguments = new Dictionary<string, JsonElement>
            {
                ["path"] = JsonSerializer.SerializeToElement(""),
                ["command"] = JsonSerializer.SerializeToElement(command)
            },
            Meta = call is null ? null : new JsonObject { [VfsBridgeGrant.MetaKey] = new VfsBridgeGrant(call.Token).ToMeta() }
        }, cancellationToken: ct);

        return JsonDocument.Parse(string.Join("\n", result.Content.OfType<TextContentBlock>().Select(c => c.Text)))
            .RootElement.Clone();
    }
}