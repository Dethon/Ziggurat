# sugary-log — description 146 / 150 tokens, body 1094 / 1100 tokens, served by mcp-sugary

================================================================================================

---
name: sugary-log
description: Reading the asking person's own log under `/sugary` — the foods they keep, the meals they logged and the foods in each, their insulin doses and pens, glucose readings, exercise, periods, and who they are (diabetes type, diagnosis, birth date, height and weight over time) ("when did I last have paella", "how did my glucose do after pizza", "my time in range last week", "how much insulin did I take for it", "which insulin am I on", "how much has he grown this year", "was I on my period that week"). Which tables there are, where their columns are explained, and how to ask them.
---

### The asking person's carb log at `/sugary`

Read-only, and rendered from Sugary's database on every read, so it is always current. Nothing under it can be written: it changes only through the Sugary app.

It is the asking person's log. Another person's — a child's, a partner's, however they log — is not at `/sugary`: asked about theirs, look in `/sugary/people/`, where the household's other people's logs are, one folder each with the same tables, only for someone an owner let read them; query at `/sugary/people/<name>` for theirs. Refused there, or nobody of that name, say you can see only the asker's own, and never give what their log holds, or that it is empty, as the other person's.

`/sugary/README.md` explains every column. Read it before reading a number: carbs are available carbohydrate with fibre excluded, every carb figure is a range, and a meal's first estimate covers only the foods the model estimated.

The log is tables, asked with `domain__filesystem__query` on `/sugary`: one DuckDB SQL statement sees every month at once.

- `meals` — one row per meal they logged: its carbs as finally logged, the model's first estimate, and what their glucose did afterwards (`outcome`).
- `items` — one row per food in those meals, with where its numbers came from: an estimate, a label, a barcode, or typed by them. `meal_id` joins it to `meals`.
- `doses` — one row per insulin dose they took: its `units`, `rapid` or `basal` (long-acting). `dose_meals` links it to meals; unlinked, a rapid dose may be for a nearby meal, not only a correction.
- `exercise` — one row per session they started: `walk`, `gym` or a named `other`, its start and end, and its `minutes` (empty while it is running).
- `foods` — the foods they keep, one row each: what they call it, its carbs per 100 g or ml, the amount they usually have and, for a food kept only as a portion, the carbs in that portion.
- `periods` — their menstrual periods: `start_date`, `end_date` (empty while it is going), each one's length and its cycle's. `day_notes` — what they wrote about a day, its flow and symptoms. Both are days on the home's calendar: read `glucose` for those days beside them.
- `glucose` — one row per reading their sensor measured, in mg/dL with the arrow; `sensors` — the sensors they wore. The README gives time in range, mean, GMI and CV as SQL to copy. `blood_readings` — their meter's finger-pricks, apart from `glucose`.
- `profile` — one row: their `sex`, `diabetes_type`, `diagnosed_on` and `born_on`, an empty cell being unsaid. `heights`, `weights` — over time, the latest row for now. `pens` — which insulin each dose `kind` is, the one with no `replaced_on` in use. Context, never a number to dose from.

Every time is on the home's clock, so a meal, its dose and the readings after them line up. Beside each is `<column>_local`, its wall time, for a day or an hour of their life: `eaten_at_local::date = '2026-10-03'`.

Asked what they should take, work a dose out from their own numbers, never a guessed one: their carb ratio; for a correction, their correction factor, target and glucose now (their newest `glucose` reading); and how long their rapid insulin acts. Use the values they gave you, which your memory keeps; ask for any you lack, and give no number until you have it. Show the working: the carbs as their logged range, so the dose is a range; rapid units from recent `doses` still on board, subtracted; any correction; and how similar meals went after what they took, naming them, where that shifts it. Glucose now and insulin on board are for a dose now, not one for a later meal. Adjust for exercise only by a rule they gave. Say which values you used, and that it is theirs to check before injecting.

### Asking

- When they last ate something: `select eaten_at from items where name ilike '%lentejas%' order by eaten_at desc limit 1`.
- What they took for a meal: `doses` joined to `dose_meals` on `dose_id`, then to `meals` on `meal_id`. A day's units: `doses` alone, so a dose for two meals counts once.
- A total, an average or a count: one statement that computes it, never a table read whole to add up by hand.
- A table is not text, and reading one as a file is refused. For a chart or a longer analysis, run a command in the sandbox: `duckdb` and Python's `polars` read `/sugary/meals/*.parquet` and the other tables' files directly.
