# 02: A page creates, edits, removes and moves files

**What to build:** The other four writes, so a page can do what the file tools do: `apps.create` (a countdown timer as `/timers/<id>/timer.json`, a note in a granted vault path), `apps.edit`, `apps.remove` (cancelling a timer) and `apps.move`. Each takes the matching file tool's own arguments by their own names and answers in that tool's result shape. A move is allowed only where both ends match a write pattern. See spec "The wire" and "The agent's write".

**Blocked by:** 01

**Status:** ready-for-agent

- [ ] `POST /_vfs/create|edit|remove|move` forwarded and answered as `run` is.
- [ ] Over the wire as a viewer: a page creates a timer that then lists under `/timers` and rings for the viewer; an edit, a remove and a move each change the mount as the tool call would.
- [ ] Each answer is the tool's own result shape.
- [ ] A move with either end outside every pattern is refused `permission_denied`, and both ends stay as they were.
- [ ] Argument errors are `invalid_argument`, named as the tool names them.
- [ ] The client library exposes `apps.create`, `apps.edit`, `apps.remove`, `apps.move`.
