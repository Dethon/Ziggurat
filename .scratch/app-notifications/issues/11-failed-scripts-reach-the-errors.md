# 11: A failed background script reaches the app's errors

**What to build:** When a background script fails, the app's errors say so and the agent can fix it. An author learns no more about another member's failed run than they already would from that member's page error. See the spec's "Storage and privacy".

**Blocked by:** 06: A background script reads the household and notifies while the app is closed

**Status:** done

- [x] A script that throws, has a syntax error, is stopped for its time, memory, calls or output, or loses its runner is an errors entry of kind `background`. It says which of these happened and names the commit. A skipped run is not a failure.
- [x] The author's own entry keeps the message and stack, bounded as page errors are, with line numbers that match their script and not the bootstrap.
- [x] Another member's is reduced: how it ended, a standard error name, and places in the script the server can check. There is no message, console output, state, fetched text or notification text. A test puts a secret in each and finds it nowhere.
- [x] A repeat of the same failure of one commit and viewer is limited, so a 5-minute script does not push other entries out. A different failure still appears.
- [x] The operator sees a household error under the app's own household, with no member's text.
- [x] The page cannot post an entry of this kind, and a deleted app's is dropped.
- [x] The skill teaches the entry. The skill tests and snapshot pass, and the apps rules are updated.

## Comments

**Done 2026-11-30.** What later tickets build on:

- **An entry** is `{time, kind: "background", viewer, origin: "published", background: {ended, commit}}`. The author's
  adds `message` and `stack`, and another member's adds `name`, `frames` and `reduced`. `ended` is one of `threw`
  (a syntax error is one too), `deadline`, `memory`, `output`, `protocol`, `died` or `lost`.
- **Line numbers were measured on the real image**: a script's first line is V8's line 4, because the function around
  it takes two and the library one. `ScriptStack` takes those away, and tests check the result on the first line,
  inside a function and after an `await`. 13's check can use `ScriptStack.Readable` as it is.
- **A syntax error has no place**: Deno's stack gives no line for one. The message is all there is, and the guide says so.
- **A call past the 200 limit does not end a run.** It is refused, so it is in the errors only if the script lets it
  throw, as `threw`.
- **The same failure is kept once a day** for each commit and person: how it ended, its standard name and the
  line it came from, not its words or its column. It is kept in memory, so a restart can repeat each one once. A script
  that fails at a different line each time is not limited.
- **How a run ended was the runner's free text**, and an app's author would now have read it. Only the launcher's own
  words for it are accepted, and any other ends the run as `lost`.
- **A flaw in this ticket's own first version was found and fixed before it was committed.** A script writes its own
  stack, of up to about a megabyte, and the pattern reading it could take quadratic time. One test stack took 14
  seconds and a worse one passed 50, while every other run waited. The stack is now cut to 16,000 characters first,
  and the whole test takes about 1 second. **The 14-second one had passed its test**, so its time was checked too.
- **18 rules were each broken on purpose, and 17 were caught.** The other was a check that did nothing, since the next
  one already removed the same lines, so it was deleted.
