# 10: A background script asks the assistant, which changes nothing through files or actions

**What to build:** A script that needs judgment asks its building agent, as a page does, and uses the answer to decide whether to notify. Nobody is there, so the turn can write no file and run no action or command. See the spec's "Asks and writes".

**Blocked by:** 06: A background script reads the household and notifies while the app is closed

**Status:** done

- [x] `apps.ask` in a script takes the page's text, schema, images and conversation, and answers with its results and envelopes. The app's instructions, approved servers, model and daily cap apply, and there is no chat and no memory.
- [x] An ask counts in the same cap as the page's, and one past it is refused with `quota_exceeded`. Owners' caps apply.
- [x] It counts against the run's deadline. A run that ends, is killed or loses its connection cancels its ask, naming the agent.
- [x] A conversation continues only for the same app, viewer and building agent within its follow-up window.
- [x] The app turn is marked as a background one. The agent believes the mark only where it believes an app turn, and the run's fresh `apps` assertion is still what proves the viewer.
- [x] **In a background turn, each file tool that writes and `exec` as a whole are refused as a tool result, and the ask goes on.** This holds when the whitelist would allow the call, with a sandbox among the app's servers and however a call arrives. The mount proxy refuses behind it. Tests show that nothing changed.
- [x] An ordinary ask writes as before, and a check's page ask is still mocked.
- [x] Other MCP tools among the approved servers still run when they need no approval. The skill and the rules say so.
- [x] The skill says to ask only after a change, with the sum behind it: every 5 minutes is 288 a day for one viewer, against a cap of 200 for the whole app. The skill tests and snapshot pass. The apps and channels rules are updated.

## Comments

**Done 2026-11-30**, in two commits: the agent's half (`bdace1e68`), then the apps server's.

**The agent**
- **The mark is `AppTurn.Background`**, so it is believed, and dropped, with the app turn. It is carried as
  `ConversationContext.ChangesNothing`, which both refusals read.
- **What changes anything is said once**, on `FileSystemOperation.Changes`. It is required, so whoever adds an operation
  has to say. The refused ones are create, edit, move, copy, delete, exec and the blob write.
- **There are two refusals, and each has tests that fail without it.** The approval client refuses the model's call.
  Behind it, the mount proxy refuses in the one call that every operation makes, however the call got there.
- **A gap was found and closed: an agent without the file tools is offered its servers' own `fs_*` tools.** They reach
  the mount without passing the file tools or the proxy. A test in an ordinary ask shows that each of the seven works
  that way. They now declare what they change, and the approval client refuses them.
- A refused call counts toward the three rounds that end an ask. A check's background ask is refused, not mocked.
- **Known gap, as the spec says:** another server's own tool still runs when it needs no approval. Nothing says which
  of them write.

**The apps server**
- **`AgentAsks.AskAsync` over an `AppAsker`** is the ask itself, and the page's handler reads its request and calls it.
  13's check can make a background ask by passing a `CheckCall` proof, its own `Wait` and `Background = true`.
- **My decision, not in the ticket: a page and a script never continue each other's conversations**, even for the same
  person and app. A script can ask about a page it fetched, in a turn that may change nothing. If the page's ask could
  continue that conversation, the same text would be in the history of a turn that may write. Each refuses the
  other's as `conversation_expired` without restarting its window. This is easy to loosen later.
- **Images are limited by the runner's line**, to about 700 KB in all (base64 in one call), where a page may send four of
  5 MB. Raising it would mean a longer line in the launcher, and running the memory gate again.
- **A flaw from 07 was found and fixed for every call.** A call past the launcher's 1 MiB line ended the run as
  `output`, though a `state.set` that large should be refused. The library now refuses any call past 1,000,000
  characters as `invalid_argument`. A script that goes round the library is still ended by the launcher.
- **An ask ends with its run**, so it has at most the run's 30 seconds. Tests cover a normal end, an error, an exit,
  the deadline and a lost connection, and each cancel names the agent. The memory kill has no test of its own.
- **Tests keep the inbox on real time.** It tells whether the agent is listening by when it last polled, so on the test's
  clock an agent would look gone after one interval.

**Rules broken on purpose: all 13 of the agent's and all 9 of the server's were caught.** One of the server's, an ask that
outlives its run, first made the tests hang rather than fail, because the server could not stop. An ask made to
outlive its run by 25 seconds instead was caught properly.

## Superseded by 17 (2026-12-01)

The user decided that "a notification must always be triggered by something deterministic, not an ai turn". Scripts no
longer have `apps.ask`, and what only served a background ask was removed (ticket 17): the marked turn, the agent's
refusal of its changes, and the conversations kept apart. The Comments above say what was built and tested before that.
