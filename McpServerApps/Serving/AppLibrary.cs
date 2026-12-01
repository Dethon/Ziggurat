using Domain.Apps;

namespace McpServerApps.Serving;

// The parts of the client library a page (AppOriginFiles) and a background script (ScriptLibrary) both
// have, word for word, so a read is called and refused the same from either. No comments: a script is
// given them on one line.
internal static class AppLibrary
{
    // A read of each file tool by its own arguments; `json(operation, path, args)` is the caller's to
    // define. A blob's bytes travel differently to each.
    public const string Reads =
        """
                    read: (filePath, options = {}) => json('read', filePath, { ...options, filePath }),
                    glob: (basePath, pattern) => json('glob', basePath, { basePath, pattern }),
                    info: path => json('info', path, { path }),
                    search: (query, options = {}) =>
                      json('search', options.filePath ?? options.directoryPath, { ...options, query }),
                    query: (path, sql, options = {}) => json('query', path, { ...options, path, sql }),
        """;

    // A value's JSON, or undefined for what no JSON can say, which the server then refuses.
    public const string JsonOf =
        """
          const jsonOf = value => {
            try {
              return JSON.stringify(value);
            } catch {
              return undefined;
            }
          };
        """;

    public const string ReadError =
        """
          class ReadError extends Error {
            constructor(operation, path, envelope) {
              super(envelope.message);
              this.name = 'ReadError';
              this.operation = operation;
              this.path = path;
              this.errorCode = envelope.errorCode;
              this.retryable = envelope.retryable === true;
              this.hint = envelope.hint;
              this.envelope = envelope;
            }
          }
        """;

    // Any other call that is refused: what a script fetches and remembers, and its viewer's settings.
    public const string CallError =
        """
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
        """;

    public const string NotificationError =
        """
          class NotificationError extends Error {
            constructor(envelope) {
              super(envelope.message);
              this.name = 'NotificationError';
              this.errorCode = envelope.errorCode;
              this.retryable = envelope.retryable === true;
              this.hint = envelope.hint;
              this.envelope = envelope;
            }
          }
        """;
}