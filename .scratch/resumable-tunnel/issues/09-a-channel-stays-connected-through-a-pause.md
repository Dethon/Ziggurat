# 09: A channel and its approvals survive a pause

**What to build:** A household's channel server (voice, web search, library or Home Assistant) keeps its connection and any approval it is waiting on through a pause. A paused channel never delays a delivery to another one. See the spec's "Channels during a pause".

**Blocked by:** 07: A turn waits for a paused server, and a new turn does not

**Status:** done

- [x] A test holds a `request_approval` on a tunnelled channel, cuts the link, lets the server return and answers. The answer reaches the turn, which asked once, and the connection never reconnected.
- [x] The same holds when the link goes **silent** just before a health check. With the relay pinging at 20 s + 20 s, the test fails because the check reconnects before the drop is noticed. With protocol 2's 10 s + 10 s it passes. Another test checks that the relay's detection stays below the check's bound.
- [x] A check waits while the tunnel is paused. If the tunnel paused at any point during a check, that check decides nothing, even if it has already resumed. A check that fails on a connected tunnel still reconnects.
- [x] Messages, cancels and alerts the server queues during a pause each arrive once and in order. The `channel_receive` cursor and redelivery rules do not change.
- [x] `request_approval` and settling wait for the tunnel. `create_conversation`, `offer_approval` and `offer_alert` answer at once as if the channel were not connected, each by its own contract.
- [x] A reply whose only target is paused waits, then arrives whole and once. With several targets, the others keep getting the reply **while it streams**, even when the pause is noticed during a send. The paused target is skipped for the rest of the turn, reported as failed, and sent only its completion after the resume, off the turn.
- [x] With one household channel paused, starting a fire for several targets reaches the others without waiting. An approval answered on another channel reaches the turn at once, even when the anchor is paused. An alert dismissed elsewhere settles every other channel at once, and the next alert does not wait.
- [x] If the tunnel closes while an approval waits, the approval ends as it does today, and a new opening starts with a new run.
- [x] Connections dialled at a URL do not change.
- [x] `channels.md` and `own-servers.md` state the rules. ADR 0011 is not edited.

## Comments

**What failed first.** 11 of the 48 tests failed before the change. A pause longer than a health check's bound made
the channel reconnect, and the approval that it held was lost, whether the drop was reported or silent.

**The silent drop is tested in proportion**, not at 20 s + 20 s: the relay notices within two thirds of the check's
bound (20 s of 30 s in a deployment). In a second test it notices only after the check has given up, and the approval
is lost. A policy test holds the real values.

**Decisions not spelled out in the spec:**

- **A conversation being created when the drop is noticed is given up**, not only one begun later, since the rest of
  its fan-out waits for it. If it had arrived, the server may have made one that nothing uses, as when a reconnect
  ends a create today.
- **A send under way when a target is left behind is not called off**, because it may have arrived. The end of the
  stream waits for it and then follows it. A target whose end was itself being sent is not sent a second one.
- **`IChannelConnection.Link` is null unless the channel goes over a tunnel.** A method returning a `Task` would have
  made every mocked channel look paused, since a mock's task is already complete.

**No change was needed** for alerts, approvals answered elsewhere, or what a server queues. Each has a new test that
passed straight away. Stopping an alert only cancels a token, so it holds up no other.

**A flaky test of mine, found by the wider run and fixed.** It held the server's answer to `tools/list`, but the
agents' registration asks for that list too, and the answer is kept. If that came first, the test waited 60 s for a
request that was never made. A wait before the hold made it fail 2 times in 2. It now connects with nothing
running the channel, and the class then passed 6 times in 6.

**Checks.** All 18 rules broken on purpose are caught. The wider channel, monitor and tunnel tests passed, 2,858 of
them with 11 skipped and E2E left out.

**After a review:** two tests could not fail, because their own wait running out counted as the error that they
expected. One was the only evidence that a drop noticed too late loses the approval. Both now look at the approval
itself, and the first at the reconnect too. They pass, so the claim holds.

**Fixed afterwards, at the user's request (2026-12-01): a health check that failed on a connected tunnel, or on a
channel dialled at a URL, could still lose a reply.** This was so before this work. It happened in three ways, each
reproduced:

1. The reconnect let go of the old client at once, which cancelled a reply on its way.
2. There was no client while it connected again, so each part of a reply sent meanwhile was refused.
3. **That cancellation passed for a stop.** `ReplyDispatcher` passed it on, so one channel's failed check ended the
   reply on every channel. A real reconnect does end the reply as `Canceled`.

Replies now go through the old client until another has taken its place. The old one is let go of once it has no
reply on its way, or after 30 s, and a pause is none of that time. A reply that is cut off fails as an `IOException`
and is not sent again, since it may have arrived. Only the turn's own token is a stop.

- **Checked:** with every health check made to fail, so that the connection is made again every few milliseconds, the
  voice reply was lost 0 times in 14 with the fix, and 10 in 14 with the old reconnect put back.
- **Still lost:** a reply that the server does not answer within the 30 s.
- **Later than before:** what waits on a server that has really gone, a reply or an approval, can take up to 30 s more
  to fail.
- **ADR 0011** says that a reply throws for the whole of a reconnect. That part is out of date. Everything else is as it
  says. The ADR is not edited; `IMcpChannelConnection` and `channels.md` say what holds.
- All 11 rules broken on purpose are caught. One got through at first, because the tests took a cancellation as well
  as a failure. The wider tests passed: 3,013, with 36 skipped and E2E left out.

