using System.Text.Json;
using Microsoft.Playwright;
using Shouldly;
using Tests.E2E.Fixtures;
using Tests.Integration.Fixtures;

namespace Tests.Integration.Clients;

// The page's own script, asked for this device's push registration as every start of the app asks, over a
// browser's push manager that says what was done to it. A real one needs a push service to register with.
public sealed class PushRegistrationScriptTests
{
    private const string Key = "AQID";

    // Each start renewed it on every device: whatever a push service still held for the old address was
    // lost with it, and an app closed before the new one was saved left its phone hearing nothing.
    [Fact]
    public async Task ARegisteredPhone_KeepsItsRegistrationAsTheAppStarts()
    {
        var started = await StartAsync("https://fcm.googleapis.com/fcm/send/kept");

        started.Done.ShouldBe(["subscribe"]);
        started.Endpoint.ShouldBe("https://fcm.googleapis.com/fcm/send/kept");
        started.OldEndpoint.ShouldBeNull();
    }

    // A Windows channel gone stale takes a push and shows nothing, and nothing says so.
    [Fact]
    public async Task AWindowsChannel_IsRenewedAsTheAppStarts_AndTheHubIsToldWhichItReplaces()
    {
        var started = await StartAsync("https://wns2-db5p.notify.windows.com/w/?token=old");

        started.Done.ShouldBe(["unsubscribe", "subscribe"]);
        started.Endpoint.ShouldBe("https://push.example/new");
        started.OldEndpoint.ShouldBe("https://wns2-db5p.notify.windows.com/w/?token=old");
    }

    // Registered under a key the deployment no longer signs with, it hears nothing, and a browser refuses
    // to register again under another beside it.
    [Fact]
    public async Task ARegistrationUnderAnotherKey_IsRenewed()
    {
        var started = await StartAsync("https://fcm.googleapis.com/fcm/send/old-key", registeredUnder: [9, 9, 9]);

        started.Done.ShouldBe(["unsubscribe", "subscribe"]);
        started.Endpoint.ShouldBe("https://push.example/new");
        started.OldEndpoint.ShouldBe("https://fcm.googleapis.com/fcm/send/old-key");
    }

    [Fact]
    public async Task ADeviceWithNoRegistration_GetsOne()
    {
        var started = await StartAsync(null);

        started.Done.ShouldBe(["subscribe"]);
        started.Endpoint.ShouldBe("https://push.example/new");
        started.OldEndpoint.ShouldBeNull();
    }

    private sealed record Started(string[] Done, string Endpoint, string? OldEndpoint);

    private static async Task<Started> StartAsync(string? registered, int[]? registeredUnder = null)
    {
        await using var browser = await SharedChromium.LeaseAsync();
        var page = await browser.NewPageAsync();
        var script = await File.ReadAllTextAsync(Path.Combine(
            TestHelpers.FindSolutionRoot(), "WebChat.Client", "wwwroot", "push-notifications.js"));

        var started = await page.EvaluateAsync<JsonElement>(
            """
            async ({ script, key, registered, registeredUnder }) => {
              const done = [];
              const registration = (endpoint, under) => ({
                endpoint,
                options: { userVisibleOnly: true, applicationServerKey: new Uint8Array(under).buffer },
                toJSON: () => ({ endpoint, keys: { p256dh: 'p', auth: 'a' } }),
                unsubscribe: async () => { done.push('unsubscribe'); current = null; return true; }
              });
              let current = registered && registration(registered, registeredUnder);
              // As browsers do: the registration there is, or a new one, and none under a second key.
              const pushManager = {
                getSubscription: async () => current,
                subscribe: async ({ applicationServerKey }) => {
                  done.push('subscribe');
                  const under = [...new Uint8Array(applicationServerKey)];
                  if (current && String([...new Uint8Array(current.options.applicationServerKey)]) !== String(under)) {
                    throw new DOMException('registered under another key', 'InvalidStateError');
                  }
                  return current ??= registration('https://push.example/new', under);
                }
              };
              const page = { atob: text => atob(text) };
              const navigator = { serviceWorker: { ready: Promise.resolve({ pushManager }) } };
              new Function('window', 'navigator', script)(page, navigator);
              const { endpoint, oldEndpoint } = await page.pushNotifications.subscribe(key);
              return { done, endpoint, oldEndpoint };
            }
            """,
            new { script, key = Key, registered, registeredUnder = registeredUnder ?? [1, 2, 3] });

        return started.Deserialize<Started>(JsonSerializerOptions.Web)!;
    }
}