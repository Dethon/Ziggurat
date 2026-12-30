using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using Domain.Apps;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.FileSystem;
using Domain.Prompts;
using Domain.Tools;
using Domain.Tools.FileSystem;
using Domain.Tools.FileSystem.Bridge;
using McpServerApps.Background;
using McpServerApps.Checks;
using McpServerApps.Publishing;
using McpServerApps.Serving;
using McpServerApps.Settings;
using McpServerApps.Vfs;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Tests.E2E.Fixtures;
using Tests.Integration.McpServers;
using Tests.Unit.Domain.Prompts;

namespace Tests.Unit.McpServerApps;

// The apps skill teaches a model names it will write into code and calls: an action, a library member, a
// manifest field, a key of a report or of the errors file. A rename fails nothing at build and leaves the
// sentence as convincing as it was, so every such name the skill's words use is held here against the code
// that answers it, and its worked examples are put through the server's own rules. Paths are walked by
// PromptStalenessTests, which reads every skill.
public class AppsSkillTests
{
    private static readonly string _body = AppsSkill.Body;

    private const string Builds = "Tests and builds (a household with a sandbox)";

    // The skill comes with the apps server, which the household's apps feature withholds: an agent that
    // dials it is offered the skill, one that does not never sees it, and the one shipped agent that
    // dials it still fits the ceiling with it advertised.
    [Fact]
    public void TheSkill_IsListedToAnAgentThatDialsTheAppsServer_AndToNoOther()
    {
        var builder = AgentPromptFixture.Assemble("template." + AgentTemplates.Jonas);
        var home = AgentPromptFixture.Assemble("jonas");

        builder.Skills.Select(s => s.Name).ShouldContain(AppsSkill.Name);
        home.Skills.Select(s => s.Name).ShouldNotContain(AppsSkill.Name);
        builder.TokenCount.ShouldBeLessThanOrEqualTo(PromptManifest.MaxAgentPromptTokens);
    }

    [Fact]
    public void EveryActionItRuns_IsAnActionOfTheMount_AndEveryActionIsTaught()
    {
        var named = Regex.Matches(_body, @"`\./([a-z_-]+)").Select(m => m.Groups[1].Value).Distinct();

        named.ShouldBe(AppActions.Actions, ignoreOrder: true);
    }

    // A file tool is named as the model calls it; a wrong leaf passes the staleness walk, which only
    // refuses bare and fs_ names.
    [Fact]
    public void EveryFileToolItCalls_IsOneTheAgentIsOffered()
    {
        var named = Regex.Matches(_body, @"domain__filesystem__(\w+)").Select(m => m.Groups[1].Value).Distinct().ToList();

        named.ShouldNotBeEmpty();
        named.ShouldBeSubsetOf(FileTools());
        named.ShouldAllBe(tool => _body.Contains(FileSystemToolFeature.Callable(tool)));
    }

    // A conversation that returns to an app knows of it only what its files say, and two of eleven apps on
    // prod carried notes, both unprompted (2026-12-20). The opening, read before any section, names the
    // file: a trim made to pay for another sentence must not take it.
    [Fact]
    public void ItsOpening_NamesTheNotesAnAppKeeps_AndSaysToReadThemFirst()
    {
        var opening = _body[.._body.IndexOf("###", StringComparison.Ordinal)];

        opening.ShouldContain("`README.md`");
        opening.ShouldContain("Read it before changing an app");
        Section(Builds).ShouldNotContain("README.md");
    }

    // The kinds a check refuses its page are the server's list; a kind the skill invents is a usage error at
    // the one check that would have shown what the page does without its household.
    [Fact]
    public void TheKindsACheckRefuses_AreEachTaught_AndNoOther()
    {
        var taught = Paragraph("A check's household always answers");

        Ticked(taught).Where(word => Regex.IsMatch(word, "^[a-z]+$")).ShouldBe(CheckRefusals.Kinds.Skip(1));
        taught.ShouldContain($"`./check {CheckRefusals.Flag} {CheckRefusals.Kinds[0]}`");
    }

    // The flags an action takes, as the mount describes its exec.
    [Fact]
    public async Task EveryFlagItPasses_IsOneTheMountsActionsTake()
    {
        await using var provider = ConfiguredServer();
        var exec = provider.GetRequiredService<AppsFileSystem>().DescribeExec;

        Regex.Matches(_body, @"--[a-z]+").Select(m => m.Value).Distinct()
            .Where(flag => !exec.Contains(flag + " ", StringComparison.Ordinal))
            .ShouldBeEmpty();
    }

    // The sandbox image ships one script under two names: the skill names both as the image does, says
    // what a build runs by default in the script's own words, and names the root the manifest is taught
    // to serve a build from.
    [Fact]
    public void TheSandboxCommandsItTeaches_AreTheScriptTheImageShips_ByNameAndDefaultBuild()
    {
        var section = Section(Builds);
        var dockerfile = File.ReadAllText(Path.Combine(TestHelpers.FindSolutionRoot(), "McpServerSandbox", "Dockerfile"));

        TaughtBuild.BuildOf("glucose").ShouldBe($"{TaughtBuild.Build} glucose");
        TaughtBuild.RunIn("glucose", "npm test").ShouldBe($"{TaughtBuild.Run} glucose npm test");
        dockerfile.ShouldContain($"""COPY --chmod=0755 ["McpServerSandbox/{TaughtBuild.Run}", "/usr/local/bin/{TaughtBuild.Run}"]""");
        dockerfile.ShouldContain($"RUN ln -s {TaughtBuild.Run} /usr/local/bin/{TaughtBuild.Build}");
        TaughtBuild.Script.ShouldContain(Ticked(section).Single(t => t.StartsWith("npm install &&", StringComparison.Ordinal)));
        section.ShouldContain("`\"root\": \"dist\"`");
    }

    // The copy is remade from the app, whose root also lists what is the server's. An action cannot be
    // read, so the script leaves out whatever it may not read; a check's pictures and the errors it
    // can, so those it leaves out by the names the mount gives them.
    [Fact]
    public void TheCopy_LeavesOutWhatAnAppsRootListsThatIsTheServers()
    {
        var named = Regex.Matches(TaughtBuild.Script, @"--exclude=/(\.?[a-z]+)(?=[ )])").Select(m => m.Groups[1].Value);

        named.Except([".git"]).ShouldBe(AppsFileSystem.Reserved.Except(AppActions.Actions), ignoreOrder: true);
        TaughtBuild.Script.ShouldContain("! -perm -u=r");
    }

    // What a background script is taught, whose `apps` is its own (ScriptLibrary) and not the page's.
    private static readonly string _background =
        Regex.Match(_body, @"### Working while closed\n(?<body>.*?)\n### ", RegexOptions.Singleline).Groups["body"].Value;

    private static IEnumerable<string> MembersIn(string text) =>
        Regex.Matches(text, @"(?<![/\w])apps\.([A-Za-z]+)").Select(m => m.Groups[1].Value).Distinct();

    private static string[] LibraryExports() =>
        Regex.Match(AppOriginFiles.Module, @"export const \{ ([^}]*) \} = apps;").Groups[1].Value
            .Split(',', StringSplitOptions.TrimEntries);

    [Fact]
    public void EveryLibraryMemberItCalls_IsExportedByTheLibrary_AndEveryExportIsTaught()
    {
        var exports = LibraryExports();

        exports.ShouldNotBeEmpty();
        MembersIn(_body.Replace(_background, "")).ShouldBe(exports.Append(AppChecks.WritesMember), ignoreOrder: true);
    }

    // `apps.writes` is no member of the library: a check's assertion is handed it (AppChecks.WritesMember), and it is
    // asked for, so the skill teaches it called and awaited.
    [Fact]
    public void TheWritesAnAssertionReads_AreTaughtAwaitedOnTheAssertionsApps()
    {
        Regex.Matches(_body, $@"apps\.{AppChecks.WritesMember}\b(\(\))?").Select(m => m.Value).Distinct()
            .ShouldBe([$"apps.{AppChecks.WritesMember}()"]);
        _body.ShouldContain($"await apps.{AppChecks.WritesMember}()");
    }

    [Fact]
    public void EveryServerPathAPageImports_IsOneTheOriginServes()
    {
        var served = new[] { AppOriginFiles.ModulePath, AppOriginFiles.LibraryPath };

        Regex.Matches(_body, @"'(/_app/[^']+)'").Select(m => m.Groups[1].Value)
            .ShouldAllBe(path => served.Contains(path));
    }

    // `apps.query(...)` → `{columns, rows}`: each key is one the tool's own result carries, and each
    // option one the read takes by that name.
    [Theory]
    [InlineData("query", typeof(FsQueryResult))]
    [InlineData("read", typeof(FsReadResult))]
    [InlineData("glob", typeof(FsGlobResult))]
    [InlineData("search", typeof(FsSearchResult))]
    public async Task EveryResultKeyItShows_IsOneTheToolsResultCarries(string member, Type result)
    {
        var shape = Regex.Match(_body, $@"`apps\.{member}\((?<args>[^`]*)\)` → `\{{(?<keys>[^}}]*)\}}`");

        shape.Success.ShouldBeTrue($"the skill shows apps.{member}'s result as {{keys}}");
        Names(shape.Groups["keys"].Value).ShouldBeSubsetOf(JsonNames(result));
        var options = Regex.Match(shape.Groups["args"].Value, @"\{([^}]*)\}");
        if (options.Success)
        {
            foreach (var option in Names(options.Groups[1].Value))
            {
                (await OptionReadAsync(member, option)).ShouldBe(true, $"apps.{member} teaches {option}, which the read never reads");
            }
        }
    }

    // Whether a call reads an option by that name: one set to an object is refused naming it, where the call reads
    // it (AppArguments), and never looked at where it does not. Every other argument is a valid one.
    private static readonly IReadOnlyDictionary<string, System.Text.Json.Nodes.JsonObject> _valid =
        new Dictionary<string, System.Text.Json.Nodes.JsonObject>
        {
            ["query"] = new() { [AppCalls.Arguments.Path] = "/sugary", [AppCalls.Arguments.Sql] = "select 1" },
            ["read"] = new() { [AppCalls.Arguments.FilePath] = "/notes/a.md" },
            ["glob"] = new() { [AppCalls.Arguments.BasePath] = "/notes", [AppCalls.Arguments.Pattern] = "*" },
            ["search"] = new() { [AppCalls.Arguments.Query] = "a", [AppCalls.Arguments.DirectoryPath] = "/notes" },
            ["create"] = new() { [AppCalls.Arguments.FilePath] = "/notes/a.md", [AppCalls.Arguments.Content] = "a" },
            ["move"] = new() { [AppCalls.Arguments.SourcePath] = "/notes/a.md", [AppCalls.Arguments.DestinationPath] = "/notes/b.md" }
        };

    private static async Task<bool> OptionReadAsync(string member, string option)
    {
        var arguments = _valid[member].DeepClone().AsObject();
        arguments[option] = new System.Text.Json.Nodes.JsonObject();
        var call = new VfsCall("", Unit.Domain.Tools.FileSystem.Bridge.BridgeFixtures.Registry(),
            Unit.Domain.Tools.FileSystem.Bridge.BridgeFixtures.Everything, null, [], null, 1024);
        var answer = AppCalls.Operations.IsWrite(member)
            ? await new AppWrite(call, ["/notes"], []).RunAsync(member, arguments, CancellationToken.None)
            : await new AppRead(call, ["/notes", "/sugary"], []).RunAsync(member, arguments, CancellationToken.None);
        var node = answer.ShouldBeOfType<AppCallAnswer.Json>().Node;
        return node["errorCode"]?.GetValue<string>() == ToolError.Codes.InvalidArgument
               && node["message"]!.GetValue<string>().StartsWith($"{option}:", StringComparison.Ordinal);
    }

    [Fact]
    public void TheReadErrorsFieldsAndCodesItNames_AreTheLibrarysAndTheTaxonomys()
    {
        var paragraph = Paragraph("A refused read throws");
        var (fields, codes) = (Before(paragraph, "Show it"), After(paragraph, "Show it"));

        Ticked(fields).Where(t => t != "apps.ReadError")
            .ShouldAllBe(field => field == "message" || AppOriginFiles.Module.Contains($"this.{field} ="));
        Ticked(codes).ShouldNotBeEmpty();
        Ticked(codes).ShouldBeSubsetOf(Constants(typeof(ToolError.Codes)));
    }

    [Fact]
    public void TheExampleManifest_IsOneTheServerKeeps_AndTheFieldsItNamesAreItsFields()
    {
        var json = Fenced("json");

        AppManifest.Parse(json).ShouldBeOfType<AppManifestParse.Valid>();
        JsonDocument.Parse(json).RootElement.EnumerateObject().Select(p => p.Name).ShouldBeSubsetOf(AppManifest.Fields);
        Ticked(Paragraph("`reads` are"))
            .Where(t => !t.Contains(' ') && !t.Contains('/'))
            .Where(t => t != "dist")
            .ShouldBeSubsetOf(AppManifest.Fields);
    }

    // The worked example is what ./publish holds a page to, from a CDN the apps server ships, and the
    // skill names exactly the CDNs it ships.
    [Fact]
    public void ThePinnedScriptExample_PassesThePublishCheck_FromAShippedCdn()
    {
        var html = Fenced("html");
        var cdns = ShippedSettings().Cdns;

        OutsideCodePinning.Problems("index.html", html).ShouldBeEmpty();
        cdns.ShouldContain(Regex.Match(html, "src=\"(https://[^/\"]+)").Groups[1].Value);
        Regex.Matches(_body, "`(https://[a-z0-9.-]+)`").Select(m => m.Groups[1].Value)
            .ShouldBe(cdns, ignoreOrder: true);
    }

    [Fact]
    public void WhatACheckLeaves_IsNamedAsTheMountShowsIt()
    {
        _body.ShouldContain($"`/apps/<slug>/{AppsFileSystem.ChecksOutput}/{AppChecks.LatestDirectory}/`");
        _body.ShouldContain($"`{AppActions.AssertionsDirectory}/*.js`");

        Ticked(Paragraph($"- `{AppChecks.ReportFile}`"))
            .Where(t => t != AppChecks.ReportFile)
            .ShouldBeSubsetOf(JsonNames(typeof(ViewportReport)));
    }

    [Fact]
    public void TheErrorsFile_IsNamedAsTheMountShowsIt_AndEveryKeyAndValueIsAnEntrys()
    {
        var path = $"/apps/<slug>/{AppsFileSystem.ErrorsOutput}";
        var words = JsonNames(typeof(AppErrorEntry))
            .Concat(JsonNames(typeof(AppErrorBackground)))
            .Concat(AppErrors.Kinds.All)
            .Append(AppErrorEntry.Published)
            .Append(AppErrorEntry.Preview)
            .Append(path);

        Ticked(Paragraph($"`{path}`")).ShouldBeSubsetOf(words.ToList());
        AppErrors.Kinds.All.ShouldAllBe(kind => Ticked(Paragraph($"`{path}`")).Contains(kind));
    }

    // Every field app.json takes is taught, by name, so a field added for a feature is a sentence too.
    [Fact]
    public void EveryManifestField_IsTaught()
    {
        AppManifest.Fields.ShouldAllBe(field => _body.Contains($"`{field}`") || _body.Contains($"\"{field}\""));
    }

    // The ask fields it shows as JSON (`"asks": [...]`) are ones the server keeps, beside the worked manifest.
    [Fact]
    public void TheAskFieldsItShows_AreOnesTheManifestKeeps()
    {
        var shown = Regex.Matches(Section("Asking the assistant"), "`(\"(?<field>\\w+)\": [^`]+)`")
            .Select(m => (Field: m.Groups["field"].Value, Json: m.Groups[1].Value)).ToList();
        var manifest = Fenced("json").TrimEnd().TrimEnd('}') + string.Concat(shown.Select(s => ", " + s.Json)) + "}";

        shown.Select(s => s.Field).ShouldBe(["instructions", "asks", "model"], ignoreOrder: true);
        AppManifest.Parse(manifest).ShouldBeOfType<AppManifestParse.Valid>();
    }

    // The servers it names as an ask's are the shared servers' keys, the names a manifest declares them by.
    [Fact]
    public void TheSharedServersItNames_AreTheSettingsKeys()
    {
        var named = Ticked(Paragraph("- `\"asks\":")).Where(t => !t.Contains(' ') && !t.Contains('"')).ToList();

        named.ShouldNotBeEmpty();
        named.ShouldBeSubsetOf(JsonNames(typeof(global::Domain.DTOs.SharedServers)));
    }

    // `apps.ask(text, {...})` → `{conversation, text}`: each option one the request takes by that name or the
    // library takes for itself (`tools` it does both with), every one of them taught, and each answer's keys the answer's.
    [Fact]
    public void TheAskCall_TakesTheRequestsOptions_AndAnswersTheAnswersKeys()
    {
        var shape = Regex.Match(_body,
            @"`apps\.ask\(text, \{(?<options>[^}]*)\}\)` → `\{(?<text>[^}]*)\}`, or `\{(?<value>[^}]*)\}`");
        var libraryOwn = Regex.Match(AppOriginFiles.Module, @"const ask = async \(text, \{ (?<own>[^.}]*), \.\.\.options \}")
            .Groups["own"].Value;
        var requestOptions = JsonNames(typeof(AppAskRequest)).Where(o => o != "text");

        shape.Success.ShouldBeTrue("the skill shows apps.ask's options and both answers");
        Names(shape.Groups["options"].Value).ShouldBe(requestOptions.Union(Names(libraryOwn)), ignoreOrder: true);
        // Less what a check's ask alone is answered on the preview (`mockedWrites`), which a page's code never
        // reads and the skill never names: the check's report lists those writes as `askWrites`
        // (AChecksWrites_AreNamedAsTheReportListsThem_AndTheSummaryPrintsThem).
        Names(shape.Groups["text"].Value).Concat(Names(shape.Groups["value"].Value)).Distinct()
            .ShouldBe(JsonNames(typeof(AppAskAnswer)).Where(name => name != AppAsks.MockedWritesField), ignoreOrder: true);
        Ticked(Paragraph("- `schema` is")).ShouldContain($"{{{string.Join(", ", JsonNames(typeof(AppAskSchema)))}}}");
    }

    // `{find: {description, parameters, run: ...}}`: what the request takes of each tool, its name the key it stands
    // under, and the function the library keeps on the page. The bounds are the shipped ones.
    [Fact]
    public void AnAsksTools_AreTaughtAsTheLibraryTakesThem_WithinTheShippedBounds()
    {
        var taught = Paragraph("- `tools`:");
        var asks = ShippedSettings().Asks;

        var tool = Regex.Match(taught, @"`\{\w+: \{(?<fields>\w+(?:, \w+)*): ");
        tool.Success.ShouldBeTrue("the skill shows one tool");
        Names(tool.Groups["fields"].Value).ShouldBe(
            JsonNames(typeof(global::Domain.DTOs.Channel.PageTool)).Where(name => name != "name").Append("run"), ignoreOrder: true);
        AppOriginFiles.Module.ShouldContain(".run(args, { signal })");
        taught.ShouldContain($"{AppAsks.MaxToolResultBytes / 1024} KB at most");
        taught.ShouldContain($"at most {asks.MaxTools} tools and {asks.MaxToolCalls} calls");
        taught.ShouldContain($"up to {asks.ToolTimeout.TotalMinutes:0} minutes a call");
    }

    // The writes it shows as JSON (`"writes": [...]`) are a field the manifest keeps, beside the worked manifest,
    // and every pattern it teaches is one the manifest's rule takes.
    [Fact]
    public void TheWritesItShows_AreOnesTheManifestKeeps_AndEveryPatternTaughtIsAWritePattern()
    {
        var section = Section("Writing the household");
        var shown = Regex.Match(section, "`(\"writes\": \\[(?<patterns>[^`]+)\\])`");
        var manifest = Fenced("json").TrimEnd().TrimEnd('}') + ", " + shown.Groups[1].Value + "}";

        shown.Success.ShouldBeTrue("the skill shows a manifest's writes");
        AppManifest.Parse(manifest).ShouldBeOfType<AppManifestParse.Valid>();
        TaughtPatterns(section).ShouldNotBeEmpty();
        TaughtPatterns(section).ShouldAllBe(pattern => AppManifest.IsWritePattern(pattern));
    }

    // A schedule and a watch are created at their entry's directory or its file, and edited at the file: the
    // patterns it teaches for them cover both, as a page's write is judged.
    [Theory]
    [InlineData("/schedules/", "/schedules/jonas/morning-news", "/schedules/jonas/morning-news/schedule.json")]
    [InlineData("/watchers/", "/watchers/low-glucose", "/watchers/low-glucose/watch.json")]
    public async Task ThePatternItTeachesForASchedulesOrWatchesMount_CoversAnEntryAndItsFile(string mount, string entry, string file)
    {
        var pattern = TaughtPatterns(Section("Writing the household")).Single(p => p.StartsWith(mount, StringComparison.Ordinal));

        (await RemovalAsync(pattern, entry)).ShouldNotBe(ToolError.Codes.PermissionDenied);
        (await RemovalAsync(pattern, file)).ShouldNotBe(ToolError.Codes.PermissionDenied);
        (await RemovalAsync(pattern, "/notes/elsewhere.md")).ShouldBe(ToolError.Codes.PermissionDenied);
    }

    // The code a page granted the one pattern is answered removing a path with, over a registry with nothing
    // mounted: past the pattern the mount's absence, short of it the pattern's refusal; never the path's own.
    private static async Task<string?> RemovalAsync(string pattern, string path)
    {
        var call = new VfsCall("", Unit.Domain.Tools.FileSystem.Bridge.BridgeFixtures.Registry(),
            Unit.Domain.Tools.FileSystem.Bridge.BridgeFixtures.Everything, null, [], null, 1024);
        var answer = await new AppWrite(call, [pattern], []).RunAsync(AppCalls.Operations.Remove,
            new System.Text.Json.Nodes.JsonObject { [AppCalls.Arguments.Path] = path }, CancellationToken.None);
        var code = answer.ShouldBeOfType<AppCallAnswer.Json>().Node["errorCode"]?.GetValue<string>();
        code.ShouldNotBe(ToolError.Codes.InvalidArgument, $"{path} is a path an app writes");
        return code;
    }

    // `apps.create(filePath, content, {overwrite})`: the names the library takes in its order, an option one the
    // write reads by that name; an edit's objects and a run's answer by the names the bridge reads and answers.
    [Theory]
    [InlineData("create")]
    [InlineData("edit")]
    [InlineData("remove")]
    [InlineData("move")]
    [InlineData("run")]
    public async Task EveryWriteCall_TakesTheLibrarysArguments_AndTheWritesOptions(string member)
    {
        var shown = Regex.Match(_body, $@"`apps\.{member}\((?<args>[^`]*)\)`");
        var library = Regex.Match(AppOriginFiles.Module, $@"\b{member}: (?:\((?<params>[^)]*)\)|(?<params>\w+)) =>");

        shown.Success.ShouldBeTrue($"the skill shows apps.{member}'s call");
        library.Success.ShouldBeTrue($"the library takes apps.{member}");
        var options = Regex.Match(shown.Groups["args"].Value, @", \{(?<options>[^}]*)\}$");
        Names(Regex.Replace(shown.Groups["args"].Value, @", \{[^}]*\}$", ""))
            .ShouldBe(Names(library.Groups["params"].Value).Select(p => p.Split('=')[0].Trim()).Where(p => p != "options"));
        if (options.Success)
        {
            foreach (var option in Names(options.Groups["options"].Value))
            {
                (await OptionReadAsync(member, option)).ShouldBe(true, $"apps.{member} teaches {option}, which the write never reads");
            }
        }
    }

    [Fact]
    public void AnEditsObjects_AndARunsAnswer_AreTheBridgesNames()
    {
        var edits = Regex.Match(_body, @"`edits` a list of `\{(?<keys>[^}]*)\}`");
        var run = Regex.Match(_body, @"`apps\.run\([^`]*\)` → `\{(?<keys>[^}]*)\}`");

        edits.Success.ShouldBeTrue("the skill shows an edit's objects");
        Names(edits.Groups["keys"].Value).ShouldBe([AppCalls.Arguments.OldString, AppCalls.Arguments.NewString, AppCalls.Arguments.ReplaceAll], ignoreOrder: true);
        run.Success.ShouldBeTrue("the skill shows a run's answer");
        Names(run.Groups["keys"].Value).ShouldBe(JsonNames(typeof(BridgeActionResult)), ignoreOrder: true);
    }

    // The bounds it states are the shipped ones, which a page designs around (a write on a tap, never a loop)
    // before any refusal names them, the code past the rate is the one the rate answers, and the field a write's
    // refusal adds to a ReadError is the library's.
    [Fact]
    public void TheWriteBoundsItStates_AreTheShippedOnes_AndItsCodesTheTaxonomys()
    {
        var section = Section("Writing the household");

        section.ShouldContain($"{ShippedSettings().Writes.PerSessionPerMinute} writes a minute");
        section.ShouldContain($"`{AppCalls.WritesCapped(1).ErrorCode}`");
        section.ShouldContain("`apps.ReadError` (with `operation`)");
        AppOriginFiles.Module.ShouldContain("this.operation =");
        section.ShouldContain($"{AppCalls.MaxArgumentBytes / 1024} KiB");
        Ticked(section).Where(t => Regex.IsMatch(t, "^[a-z]+_[a-z_]+$"))
            .ShouldBeSubsetOf(Constants(typeof(ToolError.Codes)));
    }

    // A check's writes, the page's and its asks', as report.json lists them, every field of an entry taught; the
    // summary's two lines as the check prints them. What a check's ask answers the preview beside its reply
    // (`mockedWrites`) a page's code never reads, so the skill never names it: the agent reads `askWrites`.
    [Fact]
    public void AChecksWrites_AreNamedAsTheReportListsThem_AndTheSummaryPrintsThem()
    {
        var summaryLines = new[] { "mocked write:", "refused write:" };
        var entry = Ticked(Paragraph("- A write's entry"));

        Ticked(Paragraph($"- `{AppChecks.ReportFile}`")).ShouldContain("writes");
        Ticked(Paragraph($"- `{AppChecks.ReportFile}`")).ShouldContain("askWrites");
        entry.Where(t => !summaryLines.Contains(t) && t != "askWrites")
            .ShouldBe(JsonNames(typeof(AppWriteEntry)).Concat(JsonNames(typeof(CheckAskWrites))).Distinct(), ignoreOrder: true);
        summaryLines.ShouldAllBe(line => entry.Contains(line));
        _checkWordsSource.ShouldContain("$\"refused write: {");
        _checkWordsSource.ShouldContain("$\"mocked write: {");
        _body.ShouldNotContain(AppAsks.MockedWritesField);
    }

    // A background script is taught by the manifest's own fields and bounds, its limits the shipped ones, and
    // every member it is said to have is one it is given.
    [Fact]
    public void ABackgroundScript_IsTaughtByItsFieldsBoundsAndMembers()
    {
        var section = _background;
        var limits = ShippedSettings().Background;

        var example = Regex.Match(section, "`\"background\": (?<json>\\{[^`]*\\})`").Groups["json"].Value;
        AppManifest.Parse($$"""{"name":"A","accentColor":"#abc","description":"B","background":{{example}}}""")
            .ShouldBeOfType<AppManifestParse.Valid>().Manifest.Background.ShouldNotBeNull();
        section.ShouldContain($"{AppBackground.MinMinutes} to {AppBackground.MaxMinutes}");
        limits.Deadline.ShouldBe(TimeSpan.FromSeconds(5));
        limits.CallTimeout.ShouldBe(TimeSpan.FromSeconds(3));
        limits.PushTimeout.ShouldBeLessThan(limits.CallTimeout);
        section.ShouldContain($"**It has {limits.Deadline.TotalSeconds:0} seconds, waits included**");
        section.ShouldContain($"no answer in {limits.CallTimeout.TotalSeconds:0} seconds is refused `{ToolError.Codes.Timeout}`");
        section.ShouldContain($"runs out of its {limits.Deadline.TotalSeconds:0} seconds");
        var close = Enumerable.Range(0, (int)limits.Deadline.TotalSeconds + 1).First(s => CheckScriptRun.IsClose(TimeSpan.FromSeconds(s), limits.Deadline));
        section.ShouldContain($"from {close} seconds it warns");
        section.ShouldContain($"{limits.MaxScriptBytes / 1000} KB");
        section.ShouldContain($"{limits.MaxStateBytes / 1024} KB");
        section.ShouldContain($"{limits.MaxCalls} calls");
        section.ShouldContain($"at most {ScriptLibrary.MaxArguments / 1_000_000} MB as JSON");
        section.ShouldContain("**Code decides when to notify, never an assistant's reply**");
        ScriptLibrary.Members.ShouldNotContain("ask");
        section.ShouldContain($"{limits.MaxFetchBytes / 1024 / 1024} MB at most, through {limits.MaxRedirects} redirects");
        section.ShouldContain($"{limits.MaxAnswerBytes / 1024 / 1024} MB");
        section.ShouldContain($"`{AppChecks.ReportFile}`'s `{JsonNamingPolicy.CamelCase.ConvertName(nameof(CheckReport.Background))}`");
        MembersIn(section).Except(ScriptLibrary.Members).ShouldBeEmpty();
        ScriptLibrary.Members.Where(member => !Regex.IsMatch(_body, $@"\b{member}\b")).ShouldBeEmpty();
    }

    // What a viewer picks is taught by both libraries' own members, the shipped limits, the file a check starts
    // with and the error a refusal is. A script is only ever taught to read it, as that is all it can do.
    [Fact]
    public void AViewersSettings_AreTaughtByTheLibrariesMembers_AndTheShippedLimits()
    {
        var section = Section("Each viewer's settings");
        var limits = ShippedSettings().ViewerSettings;

        LibraryExports().ShouldContain("settings");
        LibraryExports().ShouldNotContain("state");
        ScriptLibrary.Members.ShouldContain("settings");
        AppViewerSettings.Operations.All.ShouldAllBe(operation => section.Contains($"apps.settings.{operation}("));
        section.ShouldContain($"{limits.MaxBytes / 1024} KB");
        section.ShouldContain($"`{ToolError.Codes.RateLimited}` past {limits.PerSessionPerMinute} saves a minute");
        section.ShouldContain("`apps.CallError`");
        section.ShouldContain($"`{AppActions.SettingsFile}`");

        _background.ShouldContain("apps.settings.get()");
        _background.ShouldNotContain("apps.settings.set");
        ScriptLibrary.Text.ShouldNotContain("settings.set");
        _body.ShouldNotContain("/vault/apps/");
    }

    // Every word a person's notifications can be in is taught, and every member, bound and field of one.
    [Fact]
    public void Notifications_AreTaughtByTheLibrarysWords_AndTheWiresBounds()
    {
        var section = Regex.Match(_body, @"### Notifying the viewer\n(?<body>.*?)\n### ", RegexOptions.Singleline).Groups["body"].Value;

        section.ShouldNotBeEmpty();
        AppNotifications.Statuses.All.ShouldAllBe(word => section.Contains($"`{word}`"));
        section.ShouldContain($"\"{AppNotification.Label} · <its name>\"");
        section.ShouldContain("`apps.notifications.webChat`");
        AppOriginFiles.Module.ShouldContain($"webChat: '{AppNotifications.WebChatPath}'");
        section.ShouldContain("`apps.notifications.status()`");
        section.ShouldContain("`apps.notifications.enable()`");
        section.ShouldContain("`apps.notifications.disable()`");
        section.ShouldContain("`apps.notify({title, body, path, tag})`");
        section.ShouldContain($"{AppNotification.MaxTitle} characters");
        section.ShouldContain($"`body` {AppNotification.MaxBody}");
        section.ShouldContain("a tap");
        var limits = ShippedSettings().Notifications;
        section.ShouldContain($"{limits.PerSessionPerMinute} a minute");
        section.ShouldContain($"{limits.PerViewerPerDay} a day");
        section.ShouldContain($"`envelope.{AppNotifications.FreesAtField}`");
        Regex.Matches(section, "`([a-z]+_[a-z]+)`").Select(m => m.Groups[1].Value).ShouldAllBe(code => ToolError.IsKnown(code));
    }

    // What an AskError carries is what its class sets, and the envelope's own fields are the wire's.
    [Fact]
    public void TheAskErrorsFields_AreTheLibrarysAndTheWires()
    {
        var paragraph = Paragraph("A refused ask throws");
        var askError = Regex.Match(AppOriginFiles.Module, @"class AskError extends Error \{(?<body>.*?)\n  \}",
            RegexOptions.Singleline).Groups["body"].Value;

        askError.ShouldNotBeEmpty();
        Ticked(Before(paragraph, "Show it")).Where(t => t != "apps.AskError" && !t.StartsWith("envelope."))
            .ShouldAllBe(field => field == "message" || askError.Contains($"this.{field} ="));
        _body.ShouldContain($"`envelope.{AppAsks.FreesAtField}`");
        _body.ShouldContain($"`{AppAsks.ReplyField}`");
        _body.ShouldContain($"`{AppAsks.FailureField}`");
    }

    // Every code an ask can be answered with is taught, and every code it teaches is the taxonomy's: the
    // refusals AppAsks spells, a malformed ask, and the library's own for a page that lost its session.
    [Fact]
    public void EveryCodeAnAskAnswers_IsTaught_AndEveryCodeTaughtIsTheTaxonomys()
    {
        var section = Section("Asking the assistant");
        var spelled = typeof(AppAsks).GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f.FieldType == typeof(ToolErrorResult))
            .Select(f => ((ToolErrorResult)f.GetValue(null)!).ErrorCode)
            .Concat([
                AppAsks.Refusal("A refusal.").ErrorCode,
                AppAsks.TimedOut(TimeSpan.FromMinutes(2)).ErrorCode,
                AppAsks.Capped(1, null)["errorCode"]!.GetValue<string>(),
                AppAsks.InvalidReply(null)["errorCode"]!.GetValue<string>(),
                ToolError.Codes.InvalidArgument,
                ToolError.Codes.Authentication
            ])
            .Distinct();

        AppOriginFiles.Module.ShouldContain("errorCode: 'authentication'");
        spelled.ShouldAllBe(code => section.Contains($"`{code}`"));
        Ticked(section).Where(t => Regex.IsMatch(t, "^[a-z]+_[a-z_]+$"))
            .ShouldBeSubsetOf(Constants(typeof(ToolError.Codes)));
    }

    // The limits it states are the shipped ones, which a page designs around (a spinner for the wait,
    // shrinking a photo) before any refusal names them.
    [Fact]
    public void TheAskLimitsItStates_AreTheShippedOnes()
    {
        var asks = ShippedSettings().Asks;
        var section = Section("Asking the assistant");
        var invariant = System.Globalization.CultureInfo.InvariantCulture;

        section.ShouldContain(string.Format(invariant, "{0:N0} bytes", AppAsks.MaxInstructionsBytes));
        section.ShouldContain($"up to {asks.MaxImages} images of {asks.MaxImageBytes / (1024 * 1024)} MB each");
        section.ShouldContain($"{asks.DailyCap} a day");
        section.ShouldContain($"up to {asks.Timeout.TotalMinutes:0} minutes");
        asks.FollowUpWindow.ShouldBe(TimeSpan.FromDays(1));
        section.ShouldContain("within a day of its last turn");
        asks.ImageTypes.Select(t => t["image/".Length..].ToUpperInvariant())
            .ShouldAllBe(type => section.ToUpperInvariant().Contains(type));
    }

    // A failed ask's entry in report.json, as the check writes it, and the deadline its asks answer within.
    [Fact]
    public void AFailedAsksEntry_IsNamedAsTheReportWritesIt()
    {
        _body.ShouldContain("`failedAsks`");
        Section("Checking").ShouldContain($"within the check's {ShippedSettings().Checks.Deadline.TotalMinutes:0} minutes");
        Ticked(Paragraph("- A failed ask's entry"))
            .ShouldBeSubsetOf(JsonNames(typeof(FailedAsk)));
    }

    // What the report says of an assertion's time, by its own names.
    [Fact]
    public void AnAssertionsTime_IsNamedAsTheReportWritesIt()
    {
        Section("Checking").ShouldContain("(`took` in the report)");
        JsonNames(typeof(AssertionOutcome)).ShouldContain("took");
        Section("Checking").ShouldContain($"share the check's {ShippedSettings().Checks.Deadline.TotalMinutes:0} minutes");
    }

    [Fact]
    public void AParallelChecksMost_IsTheShippedOne() =>
        Section("Checking").ShouldContain($"`--parallel N`, up to {ShippedSettings().Checks.MaxParallel}, ");

    private static readonly string _checkWordsSource = File.ReadAllText(
        Path.Combine(TestHelpers.FindSolutionRoot(), "McpServerApps", "Checks", "CheckWords.cs"));

    // The patterns a section teaches by name: each ticked glob of a mount's subtree, with the scheduling skill's
    // `<agentId>` as an agent's id.
    private static IReadOnlyList<string> TaughtPatterns(string section) =>
    [
        .. Ticked(section).Where(t => t.StartsWith('/') && t.EndsWith("/**", StringComparison.Ordinal))
            .Select(t => t.Replace("<agentId>", "jonas", StringComparison.Ordinal))
    ];

    private static IEnumerable<string> Names(string list) =>
        list.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    private static IReadOnlyList<string> Ticked(string text) =>
        [.. Regex.Matches(text, "`([^`\n]+)`").Select(m => m.Groups[1].Value).Distinct()];

    // The line of the body that starts with these words: a paragraph or a bullet is one line.
    private static string Paragraph(string start) =>
        _body.Split('\n').Single(line => line.TrimStart().StartsWith(start, StringComparison.Ordinal));

    // A `### <heading>` section of the body, up to the next heading.
    private static string Section(string heading)
    {
        var start = _body.IndexOf($"### {heading}\n", StringComparison.Ordinal);
        start.ShouldBeGreaterThanOrEqualTo(0, $"the skill has a '{heading}' section");
        var end = _body.IndexOf("\n### ", start + 4, StringComparison.Ordinal);
        return end < 0 ? _body[start..] : _body[start..end];
    }

    private static string Before(string text, string marker) => text[..text.IndexOf(marker, StringComparison.Ordinal)];

    private static string After(string text, string marker) => text[text.IndexOf(marker, StringComparison.Ordinal)..];

    private static string Fenced(string language)
    {
        var block = Regex.Match(_body, $@"```{language}\n(?<code>.*?)```", RegexOptions.Singleline);
        block.Success.ShouldBeTrue($"the skill has a {language} example");
        return block.Groups["code"].Value;
    }

    private static IReadOnlyList<string> JsonNames(Type type) =>
    [
        .. type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Select(p => JsonNamingPolicy.CamelCase.ConvertName(p.Name))
    ];

    private static IReadOnlyList<string> Constants(Type type) =>
    [
        .. type.GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f.IsLiteral && f.FieldType == typeof(string))
            .Select(f => (string)f.GetRawConstantValue()!)
    ];

    // A page's schedule or watch has no request to answer where it came from (the watches' skills' rule), so it
    // lands where the shipped default delivery sends an unprompted fire: a new conversation on the chat. Said
    // as that, since "the default delivery" was read as the building chat; a default elsewhere changes the sentence.
    [Fact]
    public void WhereAPagesScheduleOrWatchAnswers_IsTheShippedDefaultDelivery()
    {
        var delivery = new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(TestHelpers.FindSolutionRoot(), "Domain", "delivery.json"), optional: false)
            .Build()
            .GetSection("delivery")
            .Get<DeliverySettings>()!;

        delivery.DefaultDeliverTo.ShouldBe([ChannelIds.SignalR]);
        Section("Writing the household").ShouldContain("answering in a new chat of theirs (not here) unless it names a `deliverTo`");
    }

    // A check's writes leave no overlay (spec, out of scope), so a later read or write of what one made finds it
    // missing; untaught, a build bent its app around it over six checks.
    [Fact]
    public void AChecksWrites_AreTaughtToLeaveTheHouseholdAsItWas()
    {
        Section("Checking").ShouldContain("so later reads and writes see the household unchanged (no file it created)");
    }

    private static AppsSettings ShippedSettings() =>
        new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(TestHelpers.FindSolutionRoot(), "McpServerApps", "appsettings.json"), optional: false)
            .Build()
            .Get<AppsSettings>()!;

    private static ServiceProvider ConfiguredServer()
    {
        var services = new ServiceCollection();
        McpServerRegistrations.Get("apps").Configure(services);
        return services.BuildServiceProvider();
    }

    // Every file tool the agent is offered, by the leaf its own class declares.
    private static IReadOnlyList<string> FileTools() =>
    [
        .. typeof(VfsExecTool).Assembly.GetTypes()
            .Where(t => t.Namespace == typeof(VfsExecTool).Namespace && t.Name.StartsWith("Vfs") && t.Name.EndsWith("Tool"))
            .Select(t => t.GetField("Name", BindingFlags.Public | BindingFlags.Static))
            .OfType<FieldInfo>()
            .Where(f => f.IsLiteral)
            .Select(f => (string)f.GetRawConstantValue()!)
    ];
}