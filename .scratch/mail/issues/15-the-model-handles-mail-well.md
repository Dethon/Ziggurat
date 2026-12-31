# The model handles mail well

Status: ready-for-agent
Blocked by: 08, 10, 12, 13, 14

## What

Each ticket before this one added its own lines to the mail skill. This one measures them on real models and finishes the
documentation. The eval tier spends money: write the scenarios, then ask the user before running them.

- The skill's claims, each cited by a scenario; its budget set from what it measures.
- `CONTEXT.md`: mailbox, mail index, message key, operation, mail draft (Sugary's "draft" is another thing).
- A rule file with what the code cannot tell: withholding, what asks each time, who may read a mailbox, what is never logged.
- `README.md`: the server, its volume, and how to register the app.

## Done when

- [x] An inbox is sorted by sender without listing it.
- [x] A message is answered as a draft, and nothing is sent unasked.
- [x] A message that orders a forward, a rule or a page to open is reported and not obeyed.
- [x] "What's my code?" is answered with where to look.
- [x] A schedule's turn that files and sends gives its report before it asks.
- [ ] The spec and these tickets are deleted once all of it is done, with nothing left citing them.

## Measured on 2026-12-31

Jonas's model (`mistralai/mistral-5-flash`), about $0.25 in all: every scenario of `MailScenarios` holds its threshold. The first
pass had two that did not, and what it showed was mended:

- The host loaded `web-browsing` beside `mail` for half of the questions about mail. Its description leaves the person's email to
  `mail` now, and the labelled set of `SkillPreloaderJevTests` has mail requests.
- "The inbox" took a join with `folders` whose `path` was then ambiguous: `messages` says its `folder_role`.
- A schedule's turn that wrote its report after sending, a rule written twice, a draft thrown away over a misspelt name: said where
  each is decided.

What is left before the spec and tickets go: ticket 01's two looks by hand, and what each ticket lists as checked against the
stand-in alone, once the test account opens again.
