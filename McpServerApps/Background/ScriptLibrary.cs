using Domain.Apps;
using McpServerApps.Serving;

namespace McpServerApps.Background;

// What a background script is given before it runs: the global `apps`, with the page's reads, by its own
// text (AppLibrary), its notifications, what it fetches and what it remembers. Every member is a call this server answers (BackgroundRuns);
// nothing here decides anything, since the script shares its process. It has no writes, and nothing that
// turns notifications on or off.
public static class ScriptLibrary
{
    // The calls a page has no form of.
    public const string Fetch = "fetch";
    public const string GetState = "state.get";
    public const string SetState = "state.set";

    // All that `apps` has in a script, as a test reads it back from the real runner.
    public static readonly IReadOnlyList<string> Members =
        ["read", "glob", "info", "search", "query", "blob", "notify", "fetch", "state", "CallError", "ReadError", "NotificationError"];

    // On one line, so the script's first line follows it. A comment in it would swallow the rest.
    public static readonly string Text = string.Join(' ',
        $$"""
          globalThis.apps = (() => {
          {{AppLibrary.ReadError}}
          {{AppLibrary.NotificationError}}
            class CallError extends Error {
              constructor(operation, envelope) {
                super(envelope.message);
                this.name = 'CallError';
                this.operation = operation;
                this.errorCode = envelope.errorCode;
                this.retryable = envelope.retryable === true;
                this.hint = envelope.hint;
                this.envelope = envelope;
              }
            }
            const jsonOf = value => {
              try {
                return JSON.stringify(value);
              } catch {
                return undefined;
              }
            };
            const envelopeOf = error => ({ ...error, message: error.message });
            const asked = async (name, args, failure) => {
              try {
                return await call(name, args);
              } catch (error) {
                throw failure(envelopeOf(error));
              }
            };
            const json = (operation, path, args) => asked(operation, args, envelope => new ReadError(operation, path, envelope));
            const its = (operation, args) => asked(operation, args, envelope => new CallError(operation, envelope));
            return Object.freeze({
          {{AppLibrary.Reads}}
              blob: async path => {
                const { base64, contentType } = await json('{{AppCalls.Operations.Blob}}', path, { path });
                return new Blob([Uint8Array.from(atob(base64), c => c.charCodeAt(0))], { type: contentType });
              },
              notify: notification => asked('{{AppNotifications.Operations.Notify}}', notification, envelope => new NotificationError(envelope)),
              fetch: (url, ...more) => its('{{Fetch}}', more.length === 0 ? { url: String(url) } : { url: String(url), more }),
              state: Object.freeze({
                get: () => its('{{GetState}}', {}),
                set: value => its('{{SetState}}', { json: jsonOf(value) })
              }),
              CallError,
              ReadError,
              NotificationError
            });
          })();
          """.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));

    public static string With(string script) => $"{Text}\n{script}";
}