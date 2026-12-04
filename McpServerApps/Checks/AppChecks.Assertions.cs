using System.Text.Json;
using Microsoft.Playwright;

namespace McpServerApps.Checks;

// The app's assertion files, run in the page.
public sealed partial class AppChecks
{
    // The member of an assertion's `apps` that reads the viewport's writes.
    public const string WritesMember = "writes";

    // An assertion file is the body of an async function run in the page: it passes when it returns (the value is
    // its message) and fails with what it throws; one cut short by the deadline is no outcome. Its `apps.writes()` is
    // answered here, over CDP (ViewportRun.WritesAsync). The run is held by its handle alone, never by a name the
    // page could replace, define first or shadow.
    private static async Task<AssertionOutcome> AssertAsync(ICDPSession cdp, ViewportRun seen, CheckAssertion assertion, CancellationToken stopped)
    {
        try
        {
            var made = (await cdp.SendAsync("Runtime.evaluate", new Dictionary<string, object>
            {
                ["expression"] = AssertionRun(assertion.Source), ["userGesture"] = true
            }))!.Value;
            if (Thrown(made) is { } unmade)
            {
                return new AssertionOutcome(assertion.File, false, unmade);
            }

            var run = made.GetProperty("result").GetProperty("objectId").GetString()!;
            while (true)
            {
                var next = (await CallAsync(cdp, run, "function () { return this.next(); }", null)).GetProperty("result").GetProperty("value");
                if (!next.TryGetProperty("asked", out _))
                {
                    return new AssertionOutcome(assertion.File, next.GetProperty("passed").GetBoolean(), next.GetProperty("message").GetString() ?? "");
                }

                await CallAsync(cdp, run, "function (listed) { this.deliver(listed); }",
                    JsonSerializer.SerializeToElement(await seen.WritesAsync(stopped), _json));
            }
        }
        catch (PlaywrightException ex) when (!stopped.IsCancellationRequested)
        {
            return new AssertionOutcome(assertion.File, false, ex.Message);
        }
    }

    private static async Task<JsonElement> CallAsync(ICDPSession cdp, string run, string function, JsonElement? argument)
    {
        var called = (await cdp.SendAsync("Runtime.callFunctionOn", new Dictionary<string, object>
        {
            ["objectId"] = run, ["functionDeclaration"] = function, ["awaitPromise"] = true, ["returnByValue"] = true, ["userGesture"] = true,
            ["arguments"] = argument is { } value ? new object[] { new Dictionary<string, object> { ["value"] = value } } : Array.Empty<object>()
        }))!.Value;
        return Thrown(called) is { } thrown ? throw new PlaywrightException(thrown) : called;
    }

    // What an evaluation threw, as the page described it.
    private static string? Thrown(JsonElement evaluated) =>
        evaluated.TryGetProperty("exceptionDetails", out var details)
            ? details.TryGetProperty("exception", out var exception) && exception.TryGetProperty("description", out var description)
                ? description.GetString()
                : details.GetProperty("text").GetString()
            : null;

    // The run of one assertion: started as it is made, asked `next()` until it has an outcome, each `writes()` it
    // awaits answering `{ asked: true }` until `deliver` hands every one waiting what was written so far.
    private static string AssertionRun(string source) =>
        $$"""
          (() => {
            const asked = [];
            let look = () => {};
            const writes = () => new Promise(resolve => {
              asked.push(resolve);
              look();
            });
            const apps = Object.freeze({ ...globalThis.apps, {{WritesMember}}: writes });
            let outcome;
            (async () => {
              try {
                const value = await (async () => {
          {{source}}
                })();
                return { passed: true, message: value === undefined || value === null ? '' : String(value) };
              } catch (error) {
                return { passed: false, message: error instanceof Error ? error.message : String(error) };
              }
            })().then(settled => {
              outcome = settled;
              look();
            });
            return {
              next: () => new Promise(resolve => {
                look = () => asked.length > 0 ? resolve({ asked: true }) : outcome && resolve(outcome);
                look();
              }),
              deliver: listed => asked.splice(0).forEach(resolve => resolve(listed))
            };
          })()
          """;
}