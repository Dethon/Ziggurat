# Contacts

Status: ready-for-agent
Blocked by: 09

## What

"What's Ana's number?" and "save this address for the plumber" work.

- `contacts/`, one file each, and a `contacts` table for `query`; kept up to date as messages are.
- Written, edited and removed under the agent's usual approvals, each an operation `./undo` puts back.
- The skill has a recipient looked up here before the person is asked for an address.

## Done when

- [ ] Read, queried, made, edited and removed; each is seen in Outlook, and a change made there is seen here.
- [ ] An edit of one field leaves the others as they were, addresses included.
- [ ] Undoing a removal gives the contact back with every field this mount shows.
- [ ] Two contacts of one name are two files.
