using Domain.Agents;
using Domain.Contracts;
using Domain.Extensions;
using Microsoft.Extensions.AI;
using Moq;

namespace Tests.Unit.Domain.Monitor;

// The thread store as the history provider uses it, one list per key, read under a lock because
// the turn appends from the monitor's thread while the test reads.
internal sealed class InMemoryLines
{
    private readonly Dictionary<string, List<ChatMessage>> _lines = [];
    private int _clears;

    // Over a test's own store, where the lines are not all it is asked for.
    public InMemoryLines(Mock<IThreadStateStore>? over = null)
    {
        var store = over ?? new Mock<IThreadStateStore>();
        store.Setup(s => s.GetMessagesAsync(It.IsAny<string>()))
            .ReturnsAsync((string key) => Snapshot(key));
        store.Setup(s => s.GetMessageCountAsync(It.IsAny<string>()))
            .ReturnsAsync((string key) => (long)(Snapshot(key)?.Length ?? 0));
        store.Setup(s => s.GetTailMessagesAsync(It.IsAny<string>(), It.IsAny<int>()))
            .ReturnsAsync((string key, int count) => Snapshot(key)?.TakeLast(count).ToArray());
        store.Setup(s => s.GetMessagesFromAsync(It.IsAny<string>(), It.IsAny<int>()))
            .ReturnsAsync((string key, int index) => [.. (Snapshot(key) ?? []).Skip(index)]);
        store.Setup(s => s.AppendMessagesAsync(It.IsAny<string>(), It.IsAny<IReadOnlyList<ChatMessage>>()))
            .Returns((string key, IReadOnlyList<ChatMessage> messages) =>
            {
                Appending?.Invoke();
                lock (_lines)
                {
                    (_lines.TryGetValue(key, out var line) ? line : _lines[key] = []).AddRange(messages);
                }

                return Task.CompletedTask;
            });
        store.Setup(s => s.DropTailAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>()))
            .ReturnsAsync((string key, int count, int lineLength) =>
            {
                lock (_lines)
                {
                    if (!_lines.TryGetValue(key, out var line) || line.Count != lineLength)
                    {
                        return false;
                    }

                    line.RemoveRange(line.Count - count, count);
                    return true;
                }
            });
        store.Setup(s => s.ClearAsync(It.IsAny<AgentKey>()))
            .Returns((AgentKey key) =>
            {
                lock (_lines)
                {
                    _lines.Remove(key.ToString());
                    _clears++;
                }

                return Task.CompletedTask;
            });
        Store = store.Object;
    }

    public IThreadStateStore Store { get; }

    // Run as messages are about to be kept.
    public Action? Appending { get; set; }

    public int Clears
    {
        get
        {
            lock (_lines)
            {
                return _clears;
            }
        }
    }

    public IReadOnlyList<ChatMessage> Line(string key) => Snapshot(key) ?? [];

    // Every message of every conversation as "role: text", failed ones marked.
    public IReadOnlyList<string> Told
    {
        get
        {
            lock (_lines)
            {
                return
                [
                    .. _lines.Values.SelectMany(line => line)
                        .Select(m => $"{(m.IsFailedTurn() ? "failed " : "")}{m.Role}: {m.Text}")
                ];
            }
        }
    }

    private ChatMessage[]? Snapshot(string key)
    {
        lock (_lines)
        {
            return _lines.TryGetValue(key, out var line) ? [.. line] : null;
        }
    }
}