# 04: A stream nobody reads holds up only itself

**What to build:** Protocol 2's negotiation and its per-stream windows. A stream that nobody reads no longer stops the rest of its tunnel, and a tunnel's reader never waits. Acks in 05 depend on this: if the reader can stop, acks stop with it and both ends can deadlock. See the spec's "The wire".

**Blocked by:** None. Can start immediately.

**Status:** done

**Protocol 2 means this ticket and 05 together. Do not merge or deploy between them**, or two incompatible protocols would both call themselves 2.

- [x] The server offers protocol 2 on its upgrade. A relay that takes it says so in `TunnelAdmitted` with the field 05 uses. The relay offers that field only to a server that asked for protocol 2.
- [x] A test leaves one stream unread until it is full, then makes calls on another stream of the same tunnel. It fails first because those calls wait, then passes. It covers both directions and back-calls.
- [x] Each stream's window is 2 MiB, and reading grants more. A single transfer larger than the window arrives whole, and a closed stream's window is forgotten.
- [x] The reader never waits for a stream's reader, for another stream or for a send. Acks and credits go through one writer. A test fills both directions at once, with both sides slow to read, and both finish.
- [x] A peer that overruns a window, or sends a bad credit (zero, negative, overflowing or of the wrong length), has its tunnel closed as a protocol violation. A credit for a stream that has just closed is ignored, because that is an ordinary race.
- [x] A new server with an old relay, and an old server with a new relay, exchange the same messages as today (the offer header is the only addition) and keep today's limit of 64 frames per stream. Both pairs are tested.
- [x] `keys` still arrives before the call signed with it, and a close still lets data that already arrived be read.
- [x] Throughput of a large transfer over loopback is measured before and after, and recorded under Comments. A clear loss is explained or fixed.
- [x] `tunnel.md` states the windows and the rule for the reader.

## Comments

**Done 2026-11-30.** What 05 builds on:

- **`TunnelSocket` is one WebSocket, `TunnelCarrier` what one end sends over however many, and `TunnelMux` the
  streams.** Counting, keeping and acks are here already; 05 adds the pause and the next socket. `admitted` is
  handled on the socket before there is a mux, which is where 05's `resume` and `resumed` belong.
- **The carrier also limits what is queued for the socket (128 KiB), which the spec did not say.** Whatever is
  queued goes first, so with only the 4 MiB limit a short call could wait behind megabytes of a file on a slow line.
- **Each message costs 64 bytes besides its own**, in the windows and in what is kept, so many tiny messages are
  bounded too.
- **`TunnelSettings.Protocol` (2)** is new and not in the spec. Set to 1 it holds an end to the old protocol, which
  turns resume off, and lets a test pair an old end with a new one.

**What master does.** In each of the three unread-stream tests (an upload, an answer and a back-call), a request on
another stream of the same tunnel got no answer within 15 s. A first version of the both-ways test also dropped
master's tunnel after about 44 s, but it was **not a valid test**: over HTTP/1.1, `HttpClient` sends the whole
upload before it reads the answer, so an echo larger than the buffers can stall with no tunnel at all. It was
replaced with separate uploads and downloads, and a raw stream written and read at once.

**Speed** (loopback, 1 GiB downloaded through one stream at a time, and 3,000 small requests, two downloads a run):

| | Download | Small request |
|---|---|---|
| Master, 3 runs | 541 to 864 MiB/s | 0.98 to 1.38 ms |
| Protocol 2, 8 runs, 7 of them | 547 to 713 MiB/s | 0.95 to 1.09 ms |
| Protocol 2, the first run after a pause | 255 and 324 MiB/s | 1.39 ms |

Runs of the same build differ by more than the two builds do, so this shows no clear loss. It does not show that
they are equal. The slow run is in a row of its own, and its cause was not looked into.

**One failure is unexplained.** The first run of the timing test on protocol 2 failed, and its message was not kept.
It did not happen again in 8 runs with an idle machine or 12 with every core busy. After the final changes, the
whole `Integration.Tunnels` set passed 12 of 12 with every core busy. 05's random cuts should find it if it is real.
