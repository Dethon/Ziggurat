# 03: A lost call says only what is known

**What to build:** A mount call that loses its connection after it started no longer says that it "was not done". It says the outcome is unknown. A call that was never sent still says nothing was done. This is a fault on master today and can ship without the rest. See the spec's "The agent during a pause", on failures.

**Blocked by:** 01: A session build asks each server for its tools once (its records carry the offline facts a mount needs)

**Status:** done

- [x] A test holds a real mount call open on a tunnelled server and closes the tunnel. It fails first on the "was not done" answer, then passes on an unknown outcome.
- [x] A call made after its tunnel closed is not sent and says so, for mounts as for tools. If the server has reconnected, it says that too.
- [x] A connection failure with no tunnel (a dialled server that went away) is also an unknown outcome, unless the request certainly never left. The test covers both cases it can tell apart; when unsure, the answer is unknown.
- [x] For operations that can change something (`fs_exec` included), the hint says to check before repeating. For reads it does not. Which operations those are comes from the one operations list, never a second one.
- [x] The code stays `transient_dependency`. Every hint still says the model cannot retry by itself after its reply. A cancelled call still ends as cancelled.
- [x] The wording is shared by `QualifiedMcpTool` and `McpFileSystemBackend`, so the two cannot drift apart.
- [x] `own-servers.md` states which failures mean "not sent" and which mean "unknown".

## Comments

**Done 2026-11-30.** `ServerLink` is what every tool and mount call goes through, so 07's wait belongs in its
`SendAsync`. A test's server must be `await using`: one left running by a failed test redials its relay's port,
and the next test's relay may have been given that port.
