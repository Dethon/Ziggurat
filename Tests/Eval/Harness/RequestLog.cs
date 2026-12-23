using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using Infrastructure.Agents.ChatClients;

namespace Tests.Eval.Harness;

// Every request a run sent its models, its workers' included, exactly as sent and in order: beside a failed run's
// dump, so a change of wording is measured against the very request that went wrong (Tests/Eval/Replay). Kept
// compressed as it goes, over a window wide enough to hold the request before: each repeats all of it.
public sealed class RequestLog(HttpMessageHandler inner) : DelegatingHandler(inner)
{
    public const string Extension = ".requests.br";

    private const int WindowBits = 24;
    private const int Quality = 5;

    private readonly MemoryStream _kept = new();
    private readonly List<string> _sent = [];
    private readonly Lock _gate = new();
    private BrotliStream? _packing;

    public RequestLog() : this(HostedConnectionPool.Shared)
    {
    }

    // What each request ended with, by its number: which one to send again is read off these in the dump.
    public IReadOnlyList<string> Sent
    {
        get
        {
            lock (_gate)
            {
                return [.. _sent];
            }
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.Content is { } content && request.RequestUri?.AbsolutePath.EndsWith("/responses", StringComparison.Ordinal) == true)
        {
            Add(await content.ReadAsStringAsync(cancellationToken));
        }

        return await base.SendAsync(request, cancellationToken);
    }

    public void Add(string body)
    {
        var request = JsonNode.Parse(body)!.AsObject();
        // One to a line.
        var line = Encoding.UTF8.GetBytes((body.Contains('\n') ? request.ToJsonString() : body) + "\n");
        lock (_gate)
        {
            _packing ??= new BrotliStream(_kept, new BrotliCompressionOptions { Quality = Quality, WindowLog2 = WindowBits }, leaveOpen: true);
            _packing.Write(line);
            _sent.Add(EndOf(request));
        }
    }

    // Once the run is over: nothing can be added after.
    public void WriteTo(string path)
    {
        lock (_gate)
        {
            _packing?.Dispose();
            File.WriteAllBytes(path, _kept.ToArray());
        }
    }

    public static IReadOnlyList<string> Read(string path)
    {
        using var reader = new StreamReader(new BrotliStream(File.OpenRead(path), CompressionMode.Decompress), Encoding.UTF8);
        return reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries);
    }

    private static string EndOf(JsonObject request)
    {
        var input = (request["input"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        return input.LastOrDefault() switch
        {
            null => "nothing",
            { } last when last["type"]?.GetValue<string>() == "function_call_output" =>
                "the result of " + (input.LastOrDefault(item =>
                    item["type"]?.GetValue<string>() == "function_call"
                    && item["call_id"]?.GetValue<string>() == last["call_id"]?.GetValue<string>())?["name"]?.GetValue<string>() ?? "a call"),
            { } last when last["role"]?.GetValue<string>() == "user" => "the person's message",
            { } last => last["role"]?.GetValue<string>() ?? last["type"]?.GetValue<string>() ?? "something else"
        };
    }

    protected override void Dispose(bool disposing)
    {
        // The handler under it is the process's own pool.
        _packing?.Dispose();
        _kept.Dispose();
    }
}