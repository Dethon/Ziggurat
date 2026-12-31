# Inbox rules

Status: done
Blocked by: 03, 05

## What

"From now on, put invoices in Facturas" makes an Outlook rule, once the person says yes.

- `rules/<name>.json`: a name, whether it is on, its order, `when`, `unless` and `do`, with folders by path; and a `rules`
  table for `query`.
- `do` may move, copy, delete to Deleted Items, mark read, set importance or a category, and stop later rules.
- Every write asks (03), a removal and a turning off included.
- The skill says a rule touches arriving mail alone, and that `./move` files what is already there.

## Done when

- [x] A rule is made, edited, reordered, turned off and removed, and Outlook shows each.
- [x] Forward, redirect and permanent delete are refused, naming the action. A rule made in Outlook that has one is
      shown whole, and can be turned off or removed.
- [x] A rule Outlook marks read-only or in error says so.
- [x] A folder renamed since is shown by its new path; a rule to a folder that does not exist is refused.
- [x] The card says in words what the rule will do.

## Seen on the real Outlook, 2026-12-31

- A changed `conditions`, `exceptions` or `actions` is **put in place of the old one**; `{}` empties it, `null` leaves it as it
  was, and a `null` inside one is refused (`RequestBodyRead`), as every change that took a condition away was until then.
- **Removing a rule was refused** as detaching a file was (ticket 11).
- `from_contains` and `to_contains` are kept in capitals, with `?` for any letter that is not plain: `Banco Ñandú` would never have
  matched. They look at the address, so only what an address can have is taken. The other conditions keep every letter.
- A rule whose folder was thrown away or erased is not marked in error. One to a folder that never was is refused
  (`MessageRuleValidationError`). No rule in error, nor a read-only one, was met.
