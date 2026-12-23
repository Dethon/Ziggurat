using System.Text;

namespace Infrastructure.Clients.Bash;

// A stream's output, capped the way the sandbox's launcher caps it (sandbox-runtime/src/output.rs, kept
// in step by hand): its first and its last bytes, `cap` of them together, and between them a line saying
// how many were left out — a build says what went wrong at its end. No character is split.
internal sealed class CappedOutput(int cap)
{
    private readonly byte[] _head = new byte[cap / 2];
    private readonly byte[] _tail = new byte[cap - cap / 2];
    private int _headLength;
    private long _pastHead;

    private int TailLength => (int)Math.Min(_pastHead, _tail.Length);

    public bool Truncated => _pastHead > _tail.Length;

    public void Push(ReadOnlySpan<byte> chunk)
    {
        var intoHead = Math.Min(chunk.Length, _head.Length - _headLength);
        chunk[..intoHead].CopyTo(_head.AsSpan(_headLength));
        _headLength += intoHead;

        var rest = chunk[intoHead..];
        _pastHead += rest.Length;
        // Only the last of a chunk longer than the end's share can be part of the end.
        var last = rest[Math.Max(0, rest.Length - _tail.Length)..];
        if (last.IsEmpty)
        {
            return;
        }

        // The end is kept in a ring: what is past the head lies at its own place modulo the ring.
        var at = (int)((_pastHead - last.Length) % _tail.Length);
        var beforeWrap = Math.Min(last.Length, _tail.Length - at);
        last[..beforeWrap].CopyTo(_tail.AsSpan(at));
        last[beforeWrap..].CopyTo(_tail);
    }

    // The text. A character a cut falls inside is left out whole rather than mangled; invalid UTF-8 the
    // command itself wrote is replaced.
    public override string ToString()
    {
        var head = _head.AsSpan(0, _headLength);
        var tail = Tail();
        if (!Truncated)
        {
            return Encoding.UTF8.GetString([.. head, .. tail]);
        }

        head = head[..Boundary(head)];
        tail = tail[tail.Take(3).TakeWhile(Continues).Count()..];
        var leftOut = _headLength + _pastHead - head.Length - tail.Length;
        return $"{Encoding.UTF8.GetString(head)}\n[{leftOut} bytes left out here]\n{Encoding.UTF8.GetString(tail)}";
    }

    private byte[] Tail()
    {
        var start = Truncated ? (int)(_pastHead % _tail.Length) : 0;
        return [.. _tail.AsSpan(start, TailLength - start), .. _tail.AsSpan(0, start)];
    }

    private static bool Continues(byte value) => (value & 0b1100_0000) == 0b1000_0000;

    // The length of the longest prefix that does not end inside a multi-byte character.
    private static int Boundary(ReadOnlySpan<byte> bytes)
    {
        var lead = bytes.Length - 1;
        while (lead >= 0 && bytes.Length - lead < 4 && Continues(bytes[lead]))
        {
            lead--;
        }

        var width = lead < 0 ? 1 : bytes[lead] switch
        {
            >= 0xF0 => 4,
            >= 0xE0 => 3,
            >= 0xC0 => 2,
            _ => 1
        };
        return lead >= 0 && lead + width > bytes.Length ? lead : bytes.Length;
    }
}