# 10: A transfer survives a pause

**What to build:** A large request or answer that is cut partway finishes after the resume, whole and once. Today Kestrel would abort a half-sent request body after about 6 s, however well the tunnel waits. See the spec's "Timeouts inside a paused tunnel".

**Blocked by:** 05: A running call survives a dropped connection

**Status:** ready-for-agent

- [ ] A test cuts a tool call's request body in the middle, pauses for longer than Kestrel's grace and resumes. It fails first with Kestrel's "data arriving too slowly", then passes with one run and the same bytes.
- [ ] The same is tested for a sandbox command's write to a mount, with a body cut in the middle. Its route has three Kestrels: the server's back-call port is a plain TCP pipe, then the gateway's and the agent's bridge route each read the body. The bridge route turns the limit off **for its own requests only**, and only after its call token is accepted.
- [ ] `MinRequestBodyDataRate` is off on tunnelled servers' listeners (extra listeners included) and on the gateway's. A server that is dialled, and the agent's other routes, keep it. The host sets it once, so no server sets its own, and a server's own Kestrel settings still apply.
- [ ] Large answers cut in the middle arrive whole after a full 60 s pause, both as one large write and as many small ones. If Kestrel's response limit ends one, that limit is turned off in the same places, and the spec's table gains the measurement.
- [ ] Copying a file larger than the buffer between a tunnelled mount and another mount survives cuts in both directions. The copy's bytes match the source's, and memory at both ends stays within the spec's limits.
- [ ] A body that keeps stalling still ends: when its tunnel closes, or at its caller's own timeout.
- [ ] The test that needs real time is one case in the heavy collections. The rest use the injected clock.
- [ ] `mcp-hosting.md` and `tunnel.md` say where the limit is off and why.
