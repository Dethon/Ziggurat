using Domain.Apps;
using McpServerApps.Serving;

namespace McpServerApps.Background;

// What a background script is given before it runs: the global `apps`, with the page's reads, by its own
// text (AppLibrary), and its notifications. Every member is a call this server answers (BackgroundRuns);
// nothing here decides anything, since the script shares its process. It has no writes, and nothing that
// turns notifications on or off.
public static class ScriptLibrary
{
    // On one line, so the script's first line follows it. A comment in it would swallow the rest.
    public static readonly string Text = string.Join(' ',
        $$"""
          globalThis.apps = (() => {
          {{AppLibrary.ReadError}}
          {{AppLibrary.NotificationError}}
            const envelopeOf = error => ({ ...error, message: error.message });
            const asked = async (name, args, failure) => {
              try {
                return await call(name, args);
              } catch (error) {
                throw failure(envelopeOf(error));
              }
            };
            const json = (operation, path, args) => asked(operation, args, envelope => new ReadError(operation, path, envelope));
            return Object.freeze({
          {{AppLibrary.Reads}}
              blob: async path => {
                const { base64, contentType } = await json('{{AppCalls.Operations.Blob}}', path, { path });
                return new Blob([Uint8Array.from(atob(base64), c => c.charCodeAt(0))], { type: contentType });
              },
              notify: notification => asked('{{AppNotifications.Operations.Notify}}', notification, envelope => new NotificationError(envelope)),
              ReadError,
              NotificationError
            });
          })();
          """.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));

    public static string With(string script) => $"{Text}\n{script}";
}