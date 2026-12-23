using Shouldly;
using Tests.Eval.Fixtures;
using Tests.Eval.Harness;
using Xunit.Abstractions;

namespace Tests.Eval.Replay;

// A change of wording measured on the request that went wrong, before a pass is paid for. Never part of any other
// tier, and never run without a spec named:
//
//   ZIGGURAT_EVAL=1 ZIGGURAT_EVAL_REPLAY=<spec.json> dotnet test --filter "Category=Eval&Tier=Replay"
//
// The report is written beside the spec, as `<spec>.report.md`.
[Trait("Category", "Eval")]
[Trait("Tier", "Replay")]
public class ReplayEvalTests(ITestOutputHelper output)
{
    [SkippableFact]
    public async Task ARequestSentAgain_InEachWording_IsReported()
    {
        var named = Environment.GetEnvironmentVariable(ReplayRun.Variable);
        var closed = ReplayRun.WhyNot(EvalGate.IsArmed, EvalGate.ApiKey, named);
        Skip.If(closed is not null, closed);

        // From the repository's root, where the command is run, and not the test's own folder.
        var spec = ReplaySpec.Read(Path.Combine(RepositoryRoot.Path, named!));
        var result = await ReplayRun.RunAsync(
            spec, ShippedDefinition.Repository.Settings.OpenRouter.ApiUrl, EvalGate.ApiKey!, CancellationToken.None);

        var report = Path.ChangeExtension(spec.Path, ".report.md");
        await File.WriteAllTextAsync(report, result.Report());
        output.WriteLine($"{result.Report()}\n{report}");
        result.Variants.ShouldAllBe(variant => variant.Answered > 0, "a wording no run was answered for says nothing");
    }
}