# Messages are filed, and filing is undone

Status: ready-for-agent
Blocked by: 06

## What

"Put everything from Iberdrola in Facturas" is one call, and "undo that" is another.

- `move` and `remove` of a message's directory for one; `./move` and `./mark` for many, by key or by a condition on `messages`.
- `--dry-run` answers the count and a sample. One run changes at most 2,000 messages and says what is left.
- Every change is an operation with an id, kept 30 days: what was where, and how far it got. `./undo` puts it back.
- A long run answers after 60 seconds with its progress and goes on; its operation file says when it is done.
- The index is written from the provider's answer to each change.
- `remove` moves to Deleted Items. Nothing here deletes for good.

## Done when

- [ ] One file of a message, its text or an attachment, is not moved or removed alone: the refusal names the directory.
- [ ] 2,000 messages are filed by one condition, within the provider's limits, and undone.
- [ ] Stopped halfway (a restart, an ended sign-in), the operation says what was done, and undo covers exactly that.
- [ ] A message moved in Outlook since is left where the person put it, and undo says so.
- [ ] A condition is trusted with no more than a query is; one that matches everything still meets the bound.
- [ ] A script files with `mv`, `rm` and `./move`, each change in the result's record and each undone.
- [ ] A schedule's turn files as the person's own turn does.
- [ ] A built app's check, which writes nowhere, changes nothing.
