# 06: Only the same server, still allowed, may resume

**What to build:** A pause is no way round a revocation, a suspension or a planned stop, and nobody else can take over a paused tunnel. See the spec's "Resuming" and "Pausing and closing".

**Blocked by:** 05: A running call survives a dropped connection

**Status:** ready-for-agent

- [ ] Every resume is verified with the accounts service first. The credential id, household, server name, `Home` and resume id must all match. A test changes each one in turn, and none resumes or disturbs the paused opening. A mismatch that is otherwise a valid open by the same server replaces it, as any fresh open does.
- [ ] Revoking a credential or suspending a household ends a paused opening on the agent **at once**. Tests do so before a resume, during the verification, and between the verification and the attach, and none resumes. Once the opening has closed, nothing can attach to it.
- [ ] A credential refused as `Revoked`, `Suspended` or `Unknown` closes the openings that this very credential opened, compared in fixed time. Any other refused credential closes nothing, and neither does `AnotherServer`. Each refusal is reported as it is today.
- [ ] While the accounts service does not answer, the opening stays paused and the server retries at the paused rate. It resumes once the service is back, if that is within the wait.
- [ ] `Replaced`, `Revoked`, `Suspended`, `Restarting`, a refusal's reason, a protocol violation and the new `Stopping` end an opening at once. A clean close without one of these reasons pauses it, even with the status code `Restarting` uses. Each case has a test.
- [x] (Done in 05.) A server whose host stops gracefully sends `Stopping`, within a short bound so that it cannot delay the stop, and its calls fail at once. An old relay reads `Stopping` as any other close. A crashed server's calls wait, or end at once when it reconnects as a new process.
- [ ] A restarted server does not have the id, so it opens fresh and its old opening closes as `Replaced`. Its streams never reach the new process.
- [ ] If a resume cannot be taken (unknown id, closed opening, impossible counts), the relay admits a fresh opening on the same socket. The server ends every old stream before it handles anything new. Counts that are missing, not a number, negative, too large or already trimmed are all tested.
- [ ] When the agent stops, it closes paused openings as well as connected ones, and nothing delays the stop.
- [ ] The id is 256 random bits, compared in fixed time and held only in memory. Tests check that it appears in no header, URL, log, metric or error.
- [ ] `tunnel.md` lists each ending and what it does. `tunnel-credentials.md` says that a resume is verified like an open.
