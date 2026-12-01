# 06: Only the same server, still allowed, may resume

**What to build:** A pause is no way round a revocation, a suspension or a planned stop, and nobody else can take over a paused tunnel. See the spec's "Resuming" and "Pausing and closing".

**Blocked by:** 05: A running call survives a dropped connection

**Status:** done

- [x] Every resume is verified with the accounts service first. The credential id, household, server name, `Home` and resume id must all match. A test changes each one in turn, and none resumes or disturbs the paused opening. A mismatch that is otherwise a valid open by the same server replaces it, as any fresh open does.
- [x] Revoking a credential or suspending a household ends a paused opening on the agent **at once**. Tests do so before a resume, during the verification, and between the verification and the attach, and none resumes. Once the opening has closed, nothing can attach to it.
- [x] A credential refused as `Revoked`, `Suspended` or `Unknown` closes the openings that this very credential opened, compared in fixed time. Any other refused credential closes nothing, and neither does `AnotherServer`. Each refusal is reported as it is today.
- [x] While the accounts service does not answer, the opening stays paused and the server retries at the paused rate. It resumes once the service is back, if that is within the wait.
- [x] `Replaced`, `Revoked`, `Suspended`, `Restarting`, a refusal's reason, a protocol violation and the new `Stopping` end an opening at once. A clean close without one of these reasons pauses it, even with the status code `Restarting` uses. Each case has a test.
- [x] (Done in 05.) A server whose host stops gracefully sends `Stopping`, within a short bound so that it cannot delay the stop, and its calls fail at once. An old relay reads `Stopping` as any other close. A crashed server's calls wait, or end at once when it reconnects as a new process.
- [x] A restarted server does not have the id, so it opens fresh and its old opening closes as `Replaced`. Its streams never reach the new process.
- [x] If a resume cannot be taken (unknown id, closed opening, impossible counts), the relay admits a fresh opening on the same socket. The server ends every old stream before it handles anything new. Counts that are missing, not a number, negative, too large or already trimmed are all tested.
- [x] When the agent stops, it closes paused openings as well as connected ones, and nothing delays the stop.
- [x] The id is 256 random bits, compared in fixed time and held only in memory. Tests check that it appears in no header, URL, log, metric or error.
- [x] `tunnel.md` lists each ending and what it does. `tunnel-credentials.md` says that a resume is verified like an open.

## Comments

**Done 2026-11-30.** What this found:

- **A revoked credential could open a new tunnel.** The relay verified it, then waited up to 10 s for the resume
  message. A revocation in that time closed the paused tunnel, so the resume failed, and the relay then opened a
  new tunnel on the earlier answer. The announcement had already gone out, so nothing closed that one. A test
  reproduced it. **Master has a shorter version of the gap on every open**, between the answer and registering
  the tunnel. That is from reading the code, not from a test on master. `TunnelRegistry.BeginAdmission` closes
  both, and the test for a new connection holds the answer back while the credential is revoked.
- **A tunnel could be resumed while it was closing**, between "ending" and "over", which were two locked steps.
  They are now one. This was found by reading the code. 300 tries on the old code did not trigger it, so the test
  that remains (40 tries) is a check and not proof.
- **A resume with no id, or a null one, crashed its request**, and one with no count was read as 0. Every field is
  now required. A resume that does not read is closed `NotResumed` and touches nothing. A count that reads but
  cannot be right gets a new tunnel.

**16 rules were each broken on purpose.** 15 were caught at first. **The resume id could be logged at `Debug` without
the test noticing**, because the test relay recorded only `Information` and above. Both test hosts now record
every level, and all 16 are caught.

A home household cannot be suspended, so these tests use another household.

**Failures with every core busy.** The tunnel tests failed in 7 of 8 runs, mostly in two tests from 05:

- **Leaves nothing behind: a race in the test.** It started once the relay had registered the tunnel. A connection
  cut before the server has read `admitted` cannot be resumed, so the server opened a new tunnel. Slowing only that
  read failed the test on its first cut, as `Replaced`, and the test passed on the same slow server once it
  waited for `IsAdmitted`. The random cuts already waited, which is why their 220 seeds never hit this.
- **Is tried often: probably the same race, not proved.** With no id, the server uses its ordinary backoff (1, 2,
  4 s), and the test waits for a 3 s one. It also passed on the slow server without the fix, though. Separately,
  `CuttableLink` counted a connection before it asked whether the link was down, and that is fixed. With both
  fixes, neither test failed in 11 full runs.
- **A small gap in the relay, found while looking.** It sent `admitted` before it registered the tunnel. A server that
  dropped straight after could have asked for a tunnel that was not there yet, been given a new one, and had it
  replaced by the late one. The tunnel is now registered first, which also means a credential that ended is
  refused before the server is told anything. Found by reading the code. No test reproduces it.
- **A lost voice reply, once in those 11 runs.** Four test setups checked channel health every 200 ms and gave each
  check only that long. Forcing checks to fail lost the reply with the same message, **in the code from before the
  tunnel changes too**: 10 of 14 runs there and 11 of 14 here, taking turns. (Small first samples, 1 of 4 and 5 of
  6, had suggested a difference.) This shows that a failed check can lose a reply, not that it caused the one
  failure. Those checks now have 30 s. **Outside tests a check has 30 s, and one that fails can still lose a
  reply. This was so before this work**, and 09 covers the case of a paused tunnel.
- **On the older code**, one of 15 runs read a leftover "before" message in `TunnelledChannelTests`. Its helper now
  waits for the message that it sent.

**For whoever merges second:** `app-notifications` (local commit bdace1e68) also adds `FileSystemOperation.Changes`.
Its session says that both mark the same seven operations, but the code was not compared. Keep its `required`
property, and one of its `Changes(toolName)` and this branch's `CanChange(toolName)`.

**Two more failures of the tests' own, in 12 runs of all the tunnel tests with every core busy on the final code:**

- **A count read too soon** (`TunnelResumeTrustTests`). The echo listener counts a connection as closed only when it
  notices, and three tests asked at once. With that count alone delayed by 400 ms, all 12 of their cases failed, and
  waiting for it passed, so the streams do end. The three rules that they hold, broken on purpose, are still caught.
- **A certificate that began before its issuer** (`LocalAuthority`, from before this work). Each took the time now, and
  the machine's clock had gone back about 2 s in between. Each now begins when its issuer does.

