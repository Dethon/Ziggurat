using System.Text;
using Shouldly;

namespace Tests.Eval.Harness;

// What a run sent its model, kept as sent: a wording is measured by sending one of these again (Tests/Eval/Replay).
public sealed class RequestLogTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("request-log-");

    public void Dispose() => _directory.Delete(recursive: true);

    private const string First = """{"model":"m","input":[{"role":"user","content":[{"type":"input_text","text":"línea 1\nlínea 2"}]}]}""";

    private const string Second =
        """{"model":"m","input":[{"role":"user","content":"hi"},{"type":"function_call","call_id":"c1","name":"domain__filesystem__glob","arguments":"{}"},{"type":"function_call_output","call_id":"c1","output":"[]"}]}""";

    [Fact]
    public async Task ModelRequests_AreKeptAsSent_InOrder_AndReadBack()
    {
        using var log = await SentAsync(("/api/v1/responses", First), ("/api/v1/responses", Second));
        var file = Path.Combine(_directory.FullName, "run.requests.br");

        log.WriteTo(file);

        RequestLog.Read(file).ShouldBe([First, Second]);
        log.Sent.ShouldBe(["the person's message", "the result of domain__filesystem__glob"]);
    }

    [Fact]
    public async Task ARequestThatIsNoModels_IsNotKept()
    {
        using var log = await SentAsync(("/api/v1/key", "{}"));

        log.Sent.ShouldBeEmpty();
    }

    // A request carries all that came before it, so a long run's are nearly one another.
    [Fact]
    public async Task ALongRunsRequests_TakeLittleMoreThanItsLast()
    {
        var random = new Random(1);
        var prompt = string.Concat(Enumerable.Range(0, 150_000).Select(_ => (char)random.Next('a', 'z')));
        using var log = await SentAsync([.. Enumerable.Range(0, 20)
            .Select(n => ("/api/v1/responses", $$"""{"instructions":"{{prompt}}","input":[{"role":"user","content":"{{n}}"}]}"""))]);
        var file = Path.Combine(_directory.FullName, "run.requests.br");

        log.WriteTo(file);

        new FileInfo(file).Length.ShouldBeLessThan(2 * prompt.Length);
        RequestLog.Read(file).Count.ShouldBe(20);
    }

    private static async Task<RequestLog> SentAsync(params (string Path, string Body)[] requests)
    {
        var log = new RequestLog(new Answering());
        using var client = new HttpClient(log, disposeHandler: false);
        foreach (var (path, body) in requests)
        {
            using var response = await client.PostAsync($"http://model.test{path}", new StringContent(body, Encoding.UTF8, "application/json"));
            response.EnsureSuccessStatusCode();
        }

        return log;
    }

    private sealed class Answering : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage());
    }
}