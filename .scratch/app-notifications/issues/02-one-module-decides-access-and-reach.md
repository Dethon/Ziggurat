# 02: One module decides who may open an app and what it reaches

**What to build:** A prefactor that changes nothing anyone sees. Deciding who may open a built app, which commit its origin serves and how the approved reach narrows it moves out of the page handler into one module. It can be asked for a viewer and their proof with no web request, so a background run will be judged exactly as a page is. See the spec's "One judgment of access and reach".

**Blocked by:** None (can start immediately)

**Status:** ready-for-agent

- [ ] Pages, reads, writes, asks and error reports all ask the module. No second copy of the decision remains.
- [ ] Its answer keeps apart open, closed, unchecked and, for the author, open with the approval unreadable or refused, so a caller may treat that last case more strictly than a page does.
- [ ] The order is unchanged: the viewer before the app, then the one 404, byte for byte.
- [ ] The existing serving, spaces, reads, writes, asks, sign-in and runtime error tests pass with no change to what they expect.
- [ ] The apps rules name the module where they named the page handler for this.
