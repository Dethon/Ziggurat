using Domain.Apps;
using Domain.Tools;
using McpServerApps.Serving;

namespace McpServerApps.Background;

// What a background script is given before it runs: the global `apps`, with the page's reads, by its own
// text (AppLibrary), its notifications and asks, what it fetches and what it remembers. Every member is a call this server answers (BackgroundCalls);
// nothing here decides anything, since the script shares its process. It has no writes, and nothing that
// turns notifications on or off.
public static class ScriptLibrary
{
    // The calls a page has no form of.
    public const string Fetch = "fetch";
    public const string Ask = "ask";
    public const string GetState = "state.get";
    public const string SetState = "state.set";

    // The most one call's arguments may be, as JSON: the launcher ends a run whose line is longer
    // (MAX_LINE), so a call that would be is refused before it is made. A convenience alone: a script that
    // goes round it is ended as it would have been.
    public const int MaxArguments = 1_000_000;

    // All that `apps` has in a script, as a test reads it back from the real runner.
    public static readonly IReadOnlyList<string> Members =
        ["read", "glob", "info", "search", "query", "blob", "notify", "fetch", "state", "ask", "AskError", "CallError", "ReadError", "NotificationError"];

    // On one line, so the script's first line follows it. A comment in it would swallow the rest.
    public static readonly string Text = string.Join(' ',
        $$"""
          globalThis.apps = (() => {
          {{AppLibrary.ReadError}}
          {{AppLibrary.NotificationError}}
          {{AppLibrary.AskError}}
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
            const base64Of = async file => {
              const bytes = new Uint8Array(await file.arrayBuffer());
              const parts = [];
              for (let i = 0; i < bytes.length; i += 32768) {
                parts.push(String.fromCharCode(...bytes.subarray(i, i + 32768)));
              }
              return btoa(parts.join(''));
            };
            const asked = async (name, args, failure) => {
              if ((jsonOf(args)?.length ?? 0) > {{MaxArguments}}) {
                throw failure({ ok: false, errorCode: '{{ToolError.Codes.InvalidArgument}}', retryable: false, message: 'One call takes at most {{MaxArguments}} characters of arguments as JSON, where a file is a third larger than its bytes.', hint: 'Send less at once.' });
              }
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
              ask: async (text, { files, ...options } = {}) => {
                const sent = files == null ? {} : { files: await Promise.all(Array.from(files, async file => ({ name: (file.name || 'image').slice(0, 100), base64: await base64Of(file) }))) };
                return asked('{{Ask}}', { ...options, text, ...sent }, envelope => new AskError(envelope));
              },
              state: Object.freeze({
                get: () => its('{{GetState}}', {}),
                set: value => its('{{SetState}}', { json: jsonOf(value) })
              }),
              AskError,
              CallError,
              ReadError,
              NotificationError
            });
          })();
          """.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));

    public static string With(string script) => $"{Text}\n{script}";
}