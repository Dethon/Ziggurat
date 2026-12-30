# The model knows when to draw, and how

Status: ready-for-agent
Blocked by: 01, 02

## What

`file_show`'s description gains two things, in about 150 tokens:

- **When**: the answer is easier seen than read (a trend, several things compared on several points, parts of a whole, a
  plan over days). Never for one number, a short list, or what a small Markdown table already says. The reply still
  says the finding in words, since Telegram and a screen reader may have only those.
- **How**: one page, no scripts, nothing from outside, charts as inline SVG with a `viewBox`, the stylesheet's names for
  every colour. Where there is a shell, a script writes the page from the data, so no figure is copied by hand.

The description is where the choice is made, and only an agent with the tool pays for it. If measuring shows it does not
move the model, move the words to a prompt section with claims (ADR 0031).

A turn does not know whether its channel draws visuals: Telegram's gets the same words and, until 04, a file.

## Check

- Measure the wording before an eval run.
- Scenarios: a week of readings asked for as a chart draws one; a comparison of several flats draws one or uses a
  table; "what is my glucose now" draws nothing; a page needing filters is offered as a built app where there are apps.
- The eval spends real calls: run it only when the user asks.
