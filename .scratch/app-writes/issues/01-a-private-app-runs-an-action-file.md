# 01: A private app runs an action file

**What to build:** The tracer bullet through every layer. A built app's manifest declares `writes`, path patterns in `fs_glob`'s syntax. A page of the app calls `apps.run(path, args)`, and the action file runs as the viewer through the building agent's mounts: a light turns on with `/ha/light.kitchen/turn_on`, an alarm is set with the alarms calendar's `create_event`, and `/timers`' `./dismiss` stops what rings. The request goes from the origin's `POST /_vfs/run`, settled as a read is, to the agent's app route and on to the bridge's action call as one bare action, never a command line and never a sandbox. The app is private (not shared), so its whole manifest applies; its author's preview and published origin both write for real. See spec sections "The grant", "The wire" and "The agent's write".

**Blocked by:** None (can start immediately)

**Status:** ready-for-agent

- [ ] `AppManifest.Parse` accepts `writes` and refuses, in the rule's words: a pattern not starting with `/`, a wildcard in the first segment, a `.` or `..` segment, anything under `/apps`. Judged on create, overwrite and edit alike.
- [ ] The wire (`AppReads` or its successor) splits reads from writes, `run` taking `{ path, args }` with `args` a JSON array of strings; the forwarded scope carries the origin's own manifest's writes (the served commit's when published, the tree's on the preview).
- [ ] `POST /_vfs/run` is settled as a read: page of that origin alone, viewer before app, the one 404, `no-store`.
- [ ] Over the wire as a viewer: a run of a covered action changes the fake mount and answers the bridge's result (stdout, stderr, exit code).
- [ ] Refused `permission_denied` with the envelope: a path no pattern covers, an operation that is neither a read nor a write, a run whose exec tool the agent is not offered or whose whitelist would ask. A malformed `args` is `invalid_argument`; a mount missing while a household server is offline is `transient_dependency`.
- [ ] A suspended household or disabled member writes nothing, refused as their reads are.
- [ ] The client library exposes `apps.run`, rejecting with `apps.ReadError` (or its renamed equivalent) carrying the envelope.
- [ ] `apps.md` (rule) states the writes contract beside the read API's.
