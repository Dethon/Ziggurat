# A send is taken; its reply is followed by one wire

Status: implemented, not deployed
Date: 2026-12-27

Agreed with the user in a grilling session on 2026-12-27, from the architecture review of that day.

## Problem

`SendMessage`, `SendRerun`, `SendSpoken` and `SendContinue` hand a message over and stream its reply in one
call. The page's send and its resume therefore both read one reply, and a send cannot return before the
reply's first chunk. `HubStream.OpenAsync` waits for that chunk under `StreamingService._streamLock`, one lock
for every topic: Continue in one conversation holds back a send in another until the model's first word
(reproduced on 6391087a3). Seven fixes to the race between the two wires since 1 November: fbef9d5f4,
f8a3010f4, e4327557a, 06e2474b4, af293261e, c8f172e01, e31cc0a5a.

## Decisions

1. **One send.** One hub call takes a turn of any kind (typed, spoken, reroll, Continue) and answers *started*,
   *queued* or *refused* with the reason. The hub alone decides between starting and queueing. *Not live* stays
   as ADR 0004 has it.
2. **One wire.** Every page follows a reply through the resume wire, the sender's included.
3. **Order** is kept within a conversation, never across conversations. No page-wide lock.
4. **Queued late** (drawn as sent, then queued by the hub): it leaves the conversation and is a chip only,
   drawn in its place as its turn starts.
5. **Refused by the hub** (signed out, unvouched, agent not listening, attachments not admitted, no such
   conversation): never taken, so words and files go back to the composer with the reason. Nobody else in a
   shared conversation sees it.
6. **Refused by the agent** before a run: kept in the history as a failed turn (Retry replaces it, the model
   never reads it), **before** the refusal is told, so a page that follows too late finds it in the history.
   On every channel. Left out: a sender who was not verified, a disabled member, another household's
   conversation. Never a schedule's or another fire's, nor an app's ask.
7. **A reply over before it is followed** is read from the history. The hub keeps an ended stream for one minute,
   and only for a page that read its state before it ended and joins after: that page is given the rest.
8. **Answer lost** (the connection drops between the send and its answer): the page asks again under the same
   id once it is live, within the ten seconds a send already waits, else the words go back to the composer.
   The hub remembers recent ids for a few minutes and repeats its first answer. A hub restart forgets them:
   accepted.
9. **Installed pages**: the old hub methods stay, over the new code.

## Goes

`_streamLock`, `ShowWhatTheHolderMissesAsync`, `SendReadsItsOwnWire`, `ReplyReadOffTheSendsWire`,
`ReplyMissed`, `ToldOfAStartWhileResuming`, `EndIfUnchanged`, voice mode's `_sendsWireOwed`. `RefusedSend`
stays on the wire for installed pages alone.

## Docs

`CONTEXT.md`, "Topic stream": no longer opened by a send. ADR 0017 and ADR 0004 stand.
