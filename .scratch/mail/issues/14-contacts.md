# Contacts

Status: done
Blocked by: 09

## What

"What's Ana's number?" and "save this address for the plumber" work.

- `contacts/`, one file each, and a `contacts` table for `query`; read whole when they are asked about, at most a minute old.
- Written, edited and removed under the agent's usual approvals, each an operation `./undo` puts back.
- The skill has a recipient looked up here before the person is asked for an address.

## Done when

- [x] Read, queried, made, edited and removed; each is seen in Outlook, and a change made there is seen here.
- [x] An edit of one field leaves the others as they were, addresses included.
- [x] Undoing a removal gives the contact back with every field this mount shows.
- [x] Two contacts of one name are two files.

## Seen on the real Outlook, 2026-12-31

- Every part is read back as it was written, a birthday's day too (1890 and 1990), and changing or clearing some leaves the rest.
- It takes 3 emails, 3 chat addresses, 2 phones at home and 2 at work, and refuses one more (`ErrorInvalidProperty`).
- **Removing one was refused** as detaching a file was (ticket 11). Removed, it goes to the deleted items; an undo makes it again.
- 250 to a page is taken.
