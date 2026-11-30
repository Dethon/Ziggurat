# 09: A channel and its approvals survive a pause

**What to build:** A household's channel server (voice, web search, library or Home Assistant) keeps its connection and any approval it is waiting on through a pause. A paused channel never delays a delivery to another one. See the spec's "Channels during a pause".

**Blocked by:** 07: A turn waits for a paused server, and a new turn does not

**Status:** ready-for-agent

- [ ] A test holds a `request_approval` on a tunnelled channel, cuts the link, lets the server return and answers. The answer reaches the turn, which asked once, and the connection never reconnected.
- [ ] The same holds when the link goes **silent** just before a health check. With the relay pinging at 20 s + 20 s, the test fails because the check reconnects before the drop is noticed. With protocol 2's 10 s + 10 s it passes. Another test checks that the relay's detection stays below the check's bound.
- [ ] A check waits while the tunnel is paused. If the tunnel paused at any point during a check, that check decides nothing, even if it has already resumed. A check that fails on a connected tunnel still reconnects.
- [ ] Messages, cancels and alerts the server queues during a pause each arrive once and in order. The `channel_receive` cursor and redelivery rules do not change.
- [ ] `request_approval` and settling wait for the tunnel. `create_conversation`, `offer_approval` and `offer_alert` answer at once as if the channel were not connected, each by its own contract.
- [ ] A reply whose only target is paused waits, then arrives whole and once. With several targets, the others keep getting the reply **while it streams**, even when the pause is noticed during a send. The paused target is skipped for the rest of the turn, reported as failed, and sent only its completion after the resume, off the turn.
- [ ] With one household channel paused, starting a fire for several targets reaches the others without waiting. An approval answered on another channel reaches the turn at once, even when the anchor is paused. An alert dismissed elsewhere settles every other channel at once, and the next alert does not wait.
- [ ] If the tunnel closes while an approval waits, the approval ends as it does today, and a new opening starts with a new run.
- [ ] Connections dialled at a URL do not change.
- [ ] `channels.md` and `own-servers.md` state the rules. ADR 0011 is not edited.
