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

## Checked against the stand-in alone

The test account is suspended (ticket 11). Seen on the real Outlook before that: where a removed contact goes, and that no move
brings it back, so an undo makes it again. To look at once it is back: every part written and read back as it was, a birthday's
day, how many addresses and phones of a kind it takes, that 250 to a page is taken, and whether its own folder of contacts is
listed among the folders.
