# Inbox rules

Status: ready-for-agent
Blocked by: 03, 05

## What

"From now on, put invoices in Facturas" makes an Outlook rule, once the person says yes.

- `rules/<name>.json`: a name, whether it is on, its order, `when`, `unless` and `do`, with folders by path; and a `rules`
  table for `query`.
- `do` may move, copy, delete to Deleted Items, mark read, set importance or a category, and stop later rules.
- Every write asks (03), a removal and a turning off included.
- The skill says a rule touches arriving mail alone, and that `./move` files what is already there.

## Done when

- [ ] A rule is made, edited, reordered, turned off and removed, and Outlook shows each.
- [ ] Forward, redirect and permanent delete are refused, naming the action. A rule made in Outlook that has one is
      shown whole, and can be turned off or removed.
- [ ] A rule Outlook marks read-only or in error says so.
- [ ] A folder renamed since is shown by its new path; a rule to a folder that does not exist is refused.
- [ ] The card says in words what the rule will do.
