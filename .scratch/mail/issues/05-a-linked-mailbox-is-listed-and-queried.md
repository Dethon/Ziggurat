# A linked mailbox is listed and queried

Status: ready-for-agent
Blocked by: 02, 04

## What

Asked "who fills my inbox?", the agent answers from one statement. `mcp-mail` runs as a shared server and mounts `/mail` for
the person whose turn it is, with one directory per linked mailbox.

- The provider contract, with Outlook as its one implementation and one contract suite for every later one.
- The index: folders and message envelopes, one row per message, each with its short key. No preview yet (07).
- `folders/` with its listings, one directory per message (its files come with 07 and 08), `query`
  over `messages` and `folders`, and a README explaining tables, paths and actions.
- `messages.parquet`, the whole index with each message's path, for a script in the sandbox.
- The first copy fills newest first and can be used meanwhile; an answer says how far back it reaches.
- The mail skill begins: when it loads, and that a question about many messages is a query, never a listing.
- Compose, the image, the server's secret, and `jonas` dialling it.

## Done when

- [ ] A folder of 50,000 messages: a listing holds 200, newest first, with the total and a pointer to `query`; a date
      glob narrows it; no listing calls the provider.
- [ ] A `GROUP BY` over 50,000 messages answers inside the engine's time bound.
- [ ] A key opens its message whatever words stand before it; in a folder it has left, the answer names where it is.
- [ ] A recursive listing stops at the messages. A mail folder whose name looks like a message's, or holds a `/`, is still
      told apart and reached.
- [ ] Nobody signed in is `permission_denied`; with no mailbox linked, the answer says where to link one. Neither looks
      like an empty mailbox.
- [ ] One person's call never reaches another's rows, in the same household or not.
- [ ] A sandbox command lists `/mail`, and reads from `messages.parquet` the paths of all 50,000. A built app does not see
      `/mail`.
- [ ] No log line or metric holds a subject, an address, a statement or a file name.
- [ ] Unlinking removes that mailbox's index.
