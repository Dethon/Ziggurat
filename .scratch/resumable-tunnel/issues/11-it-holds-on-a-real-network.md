# 11: It holds on a real network

**What to build:** Proof on a real stack, through the real proxy, with a server or outpost on another machine where possible. **Run it only when the user asks**, because it needs a running stack and a second machine. It must never point at the deployment's host.

**Blocked by:** 02: A server's mounts arrive with the connection; 06: Only the same server, still allowed, may resume; 07: A turn waits for a paused server, and a new turn does not; 08: A stopped or killed call changes nothing later; 09: A channel and its approvals survive a pause; 10: A transfer survives a pause

**Status:** ready-for-human

- [ ] The full `dotnet test` and the sandbox crate's `cargo test` pass first. Any change in how long the suite takes is recorded.
- [ ] A long outpost command, a sandbox command writing to a mount, a voice approval and a large copy each survive: **reloading Caddy**, which also shows how it closes a tunnel; cutting the network for a few seconds; a silent drop; and a change of network, such as Wi-Fi to a phone's hotspot. Each runs once.
- [ ] An outage longer than 60 s, an agent restart, a server restart, Stop during a drop and a revocation during a drop each end as the spec says. The time from Stop to the command's end is measured. So is how long a voice turn stays silent while it waits for a paused server.
- [ ] A laptop that sleeps for longer than the wait reconnects as a new opening, and the old command has ended.
- [ ] An old outpost with the new agent, and a new outpost with the old agent, both work without resume. Both use published binaries.
- [ ] With some network delay added, the time to build a session is compared with master's. The requests each server receives and how long pauses last are recorded.
- [ ] Results go under Comments, with anything that behaved differently from the spec. If 60 s or the 5 s retry proves wrong, the numbers go to the user before anything changes.
