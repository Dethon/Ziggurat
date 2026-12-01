# 02: One module decides who may open an app and what it reaches

**What to build:** A prefactor that changes nothing anyone sees. Deciding who may open a built app, which commit its origin serves and how the approved reach narrows it moves out of the page handler into one module. It can be asked for a viewer and their proof with no web request, so a background run will be judged exactly as a page is. See the spec's "One judgment of access and reach".

**Blocked by:** None (can start immediately)

**Status:** done

- [x] Pages, reads, writes, asks and error reports all ask the module. No second copy of the decision remains.
- [x] Its answer keeps apart open, closed, unchecked and, for the author, open with the approval unreadable or refused, so a caller may treat that last case more strictly than a page does.
- [x] The order is unchanged: the viewer before the app, then the one 404, byte for byte.
- [x] The existing serving, spaces, reads, writes, asks, sign-in and runtime error tests pass with no change to what they expect.
- [x] The apps rules name the module where they named the page handler for this.

## Comments

**Done (2026-11-30).** What later tickets build on:

- `AppAccess.OfAsync(person, proof, origin, ct)` is the one judgment, with no request in it. It answers
  `AppOpening.Open(App, Served, Approval)`, `Closed` or `Unchecked`. `Served` carries the manifest as already
  narrowed. The caller settles who the person is first, as `AppPages.SettleAsync` does.
- `Approval` is an `ApprovalReading`: `Settled`, or for the author's own published app `Unreadable` or `Refused`.
  **A background run goes on only when it is `Settled`.** A page still opens on the other two with no writes, and
  their words stay in `AppPages`.
- `ServedFiles` (with `WorkingTreeFiles` and `CommitFiles`) has a file of its own, and
  `CommitFiles.RepositoryFileAsync` reads the script of the served commit.
- The mount's delete and publish still read the spaces through `AppSharing`. They ask other questions (is it
  shared, what waits on an owner), so they are no second copy.
- No test was edited. The 607 apps tests passed before and after, and the check, ask cap, app turn and server
  contract tests pass.
