using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Shouldly;
using Tests.Eval.Harness;
using Tests.Integration.Fixtures;

namespace Tests.Eval.Replay;

// One request a run sent, sent again as it was and with a wording changed, and what the model did next each time:
// the harness of it, against a fake provider.
public sealed class ReplayTests : IDisposable
{
    private const string Kept =
        """
        {"model":"m","stream":true,"instructions":"Search before you edit.","tools":[{"type":"function","name":"text_edit","description":"Edits a file."}],"input":[{"type":"function_call","call_id":"c1","name":"text_edit","arguments":"{}"},{"type":"function_call_output","call_id":"c1","output":"{\"ok\":false,\"hint\":\"Nothing like it.\"}"}]}
        """;

    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("replay-");

    public void Dispose() => _directory.Delete(recursive: true);

    [Fact]
    public async Task EachWording_IsSentAsManyTimes_AndWhatCameNextIsCounted()
    {
        await using var provider = await FakeOpenRouter.StartAsync();
        provider.Script([.. Enumerable.Repeat<Func<JsonObject, string>>(Reads, 8)]);
        var spec = Spec("""
            {"requests":"run.requests.br","runs":4,"wanted":"^file_read ","variants":[
              {"name":"says where","replace":[{"old":"Nothing like it.","new":"Read the file again."}]}]}
            """);

        var result = await ReplayRun.RunAsync(spec, provider.ApiUrl, "key", CancellationToken.None);

        provider.Requests.Count.ShouldBe(8);
        provider.Requests.Count(request => JsonNode.DeepEquals(request.Body, JsonNode.Parse(Kept))).ShouldBe(4, "the baseline is the request as it was");
        result.Variants.Select(variant => (variant.Name, variant.Answered, variant.Wanted))
            .ShouldBe([(ReplayRun.AsSent, 4, 0), ("says where", 4, 4)]);
        result.Variants[0].NextSteps.ShouldBe([("reply", 4)]);
        result.Variants[1].NextSteps.ShouldBe([("file_read", 4)]);
        var report = result.Report();
        report.ShouldContain("| says where | 4 of 4 | 4 (100%) | 0.029 | file_read ×4 |");
        report.ShouldContain("file_read {\"filePath\":\"/vault/a.md\"}");
    }

    // Wherever the words are: the prompt, a tool's description, a result the model was sent.
    [Theory]
    [InlineData("Search before you edit.")]
    [InlineData("Edits a file.")]
    [InlineData("Nothing like it.")]
    public void AWording_IsChangedWhereverTheRequestHoldsIt(string old)
    {
        var changed = ReplayRun.Changed(Kept, new ReplayVariant("other", [new Replacement(old, "Otherwise.")]));

        changed.ToJsonString().ShouldContain("Otherwise.");
        changed.ToJsonString().ShouldNotContain(old);
    }

    // A change that changes nothing would measure one wording against itself.
    [Fact]
    public void AWordingTheRequestDoesNotHold_IsRefused_NamingIt() =>
        Should.Throw<InvalidOperationException>(() =>
                ReplayRun.Changed(Kept, new ReplayVariant("other", [new Replacement("Not in it.", "Otherwise.")])))
            .Message.ShouldContain("'other' changes \"Not in it.\", which is nowhere in the request");

    // A run the provider refused says nothing of the wording.
    [Fact]
    public async Task ARunTheProviderRefused_IsCountedApart_WithWhatItSaid()
    {
        await using var provider = await FakeOpenRouter.StartAsync();
        provider.Refuse(HttpStatusCode.TooManyRequests, "Slow down");

        var result = await ReplayRun.RunAsync(Spec("""{"requests":"run.requests.br","runs":2,"variants":[]}"""), provider.ApiUrl, "key", CancellationToken.None);

        var asSent = result.Variants.ShouldHaveSingleItem();
        asSent.Answered.ShouldBe(0);
        asSent.Runs.ShouldAllBe(run => run.Problem!.Contains("429") && run.Problem.Contains("Slow down"));
    }

    [Fact]
    public void TheRequestAsked_IsTheOneSent_AndTheLastUnlessNamed()
    {
        Spec("""{"requests":"run.requests.br","variants":[]}""").Sent().ShouldBe(Kept);
        Spec("""{"requests":"run.requests.br","request":0,"variants":[]}""").Sent().ShouldBe("""{"model":"m","input":[]}""");
        Should.Throw<InvalidOperationException>(() => Spec("""{"requests":"run.requests.br","request":2,"variants":[]}""").Sent())
            .Message.ShouldContain("holds 2 requests, numbered from 0");
    }

    [Fact]
    public void AMisspeltField_IsRefused_RatherThanLeftOut() =>
        Should.Throw<JsonException>(() => Spec("""{"requests":"run.requests.br","run":2,"variants":[]}"""));

    // How likely so large a difference is if the wording made none (Fisher's exact test, both ways).
    [Theory]
    [InlineData(3, 3, 12, 1)]
    [InlineData(0, 3, 3, 0.1)]
    [InlineData(3, 9, 12, 0.039)]
    [InlineData(0, 12, 12, 0.0000007)]
    public void Chance_IsFishersExactTest(int before, int after, int runs, double chance) =>
        ReplayRun.Chance(before, runs, after, runs).ShouldBe(chance, 0.001);

    [Theory]
    [InlineData(false, "key", "spec.json", false)]
    [InlineData(true, null, "spec.json", false)]
    [InlineData(true, "key", null, false)]
    [InlineData(true, "key", "spec.json", true)]
    public void TheTier_IsClosed_UnlessArmed_WithAKey_AndASpecNamed(bool armed, string? key, string? spec, bool open) =>
        (ReplayRun.WhyNot(armed, key, spec) is null).ShouldBe(open);

    private static string Reads(JsonObject request) => request.ToJsonString().Contains("Read the file again.")
        ? FakeOpenRouter.CallingTool("domain__filesystem__file_read", """{"filePath":"/vault/a.md"}""")
        : FakeOpenRouter.Saying("I could not find it.");

    private ReplaySpec Spec(string json)
    {
        using var log = new RequestLog();
        log.Add("""{"model":"m","input":[]}""");
        log.Add(Kept);
        log.WriteTo(Path.Combine(_directory.FullName, "run.requests.br"));
        var path = Path.Combine(_directory.FullName, "spec.json");
        File.WriteAllText(path, json);
        return ReplaySpec.Read(path);
    }
}