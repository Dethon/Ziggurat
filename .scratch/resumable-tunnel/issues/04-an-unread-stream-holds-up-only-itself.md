# 04: A stream nobody reads holds up only itself

**What to build:** Protocol 2's negotiation and its per-stream windows. A stream that nobody reads no longer stops the rest of its tunnel, and a tunnel's reader never waits. Acks in 05 depend on this: if the reader can stop, acks stop with it and both ends can deadlock. See the spec's "The wire".

**Blocked by:** None. Can start immediately.

**Status:** ready-for-agent

**Protocol 2 means this ticket and 05 together. Do not merge or deploy between them**, or two incompatible protocols would both call themselves 2.

- [ ] The server offers protocol 2 on its upgrade. A relay that takes it says so in `TunnelAdmitted` with the field 05 uses. The relay offers that field only to a server that asked for protocol 2.
- [ ] A test leaves one stream unread until it is full, then makes calls on another stream of the same tunnel. It fails first because those calls wait, then passes. It covers both directions and back-calls.
- [ ] Each stream's window is 2 MiB, and reading grants more. A single transfer larger than the window arrives whole, and a closed stream's window is forgotten.
- [ ] The reader never waits for a stream's reader, for another stream or for a send. Acks and credits go through one writer. A test fills both directions at once, with both sides slow to read, and both finish.
- [ ] A peer that overruns a window, or sends a bad credit (zero, negative, overflowing or of the wrong length), has its tunnel closed as a protocol violation. A credit for a stream that has just closed is ignored, because that is an ordinary race.
- [ ] A new server with an old relay, and an old server with a new relay, exchange the same messages as today (the offer header is the only addition) and keep today's limit of 64 frames per stream. Both pairs are tested.
- [ ] `keys` still arrives before the call signed with it, and a close still lets data that already arrived be read.
- [ ] Throughput of a large transfer over loopback is measured before and after, and recorded under Comments. A clear loss is explained or fixed.
- [ ] `tunnel.md` states the windows and the rule for the reader.
