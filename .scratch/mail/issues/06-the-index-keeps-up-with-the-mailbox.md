# The index keeps up with the mailbox

Status: ready-for-agent
Blocked by: 05

## What

Mail that arrives, moves, is read or is deleted in Outlook shows here without a full copy again. A read more than a minute
after the last refresh refreshes first, and a background pass runs every 15 minutes.

One place decides how the provider is called: batches of 20 whose requests run in turn, at most four batches at once per
mailbox, waiting as it is told to.

## Done when

- [ ] A message that arrived, moved, changed its read mark or was deleted, and a folder made, renamed or removed: each
      is seen on the next read.
- [ ] A lost cursor starts that folder again, and its messages keep their keys.
- [ ] Throttled whole or inside a batch, only what was throttled is asked again, after the wait it was given.
- [ ] With the provider away, a read answers from the index and says how old it is.
- [ ] The background pass skips a disabled member, a suspended household and an ended sign-in.
- [ ] Two reads at once refresh once.
