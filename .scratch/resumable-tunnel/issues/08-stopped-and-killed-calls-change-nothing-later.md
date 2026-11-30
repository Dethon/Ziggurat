# 08: A stopped or killed call changes nothing later

**What to build:** A request that had not arrived when its caller gave up never takes effect after a resume. A command that Stop could not reach ends once its server hears of it or its wait runs out. Sandbox commands keep their rule: **a killed command commits nothing**. See the spec's "The wire" (withdrawing) and "Timeouts inside a paused tunnel".

**Blocked by:** 05: A running call survives a dropped connection

**Status:** ready-for-agent

- [ ] When the end that opened a stream closes or resets it, its undelivered `Data` is emptied in place, so the counts do not change. A test covers data that never arrived, data that arrived without its ack, and a request that arrived in part. In none of them does a request run after its caller gave up.
- [ ] The other end's data is never withdrawn. A server that writes its whole answer and closes straight away, just before a cut, still delivers all of it.
- [ ] Pressing Stop on a call whose request never arrived means it never runs. Pressing Stop on a running `fs_exec` during a pause kills the whole process tree as soon as the tunnel resumes. If it never resumes, the tree is killed when the server's own wait ends. Both use the real outpost.
- [ ] A command whose own timeout passes during a pause is killed then, and its result arrives after the resume.
- [ ] **On the real sandbox image**, a command's write to a mount is still undelivered when the tunnel drops and the command times out during the pause. After the resume, the write was not made. The same test uses a rename, a delete and an action, and a command killed by Stop.
- [ ] Work past the bridge's gate before the drop finishes and is in the change log, as today. A write that completed normally is never withdrawn, including one whose answer was still on its way back.
- [ ] After Stop, the agent refuses that command's mount operations at once, whatever state the tunnel is in.
- [ ] `tunnel.md` and `sandbox.md` state the rules, including how long a stopped command on an outpost can keep running: until the outpost notices the drop (about 40 s at most), plus 60 s.
