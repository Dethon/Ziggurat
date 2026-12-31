# Attachments open and bodies are searched

Status: done
Blocked by: 07

## What

"Find the invoice from the plumber and tell me the total" works: words in a body are found, and the PDF opens as any file.

- Attachments are in `attachments/` of the message's own directory, named in `message.md`, and read, shown or copied as files
  elsewhere are.
- `text_search` asks the provider, answers in the mount's own paths, and says when it stopped at the provider's most (275, seen 2026-12-31).

## Done when

- [x] A PDF, a picture and a recording are each read as they are from another mount; one sandbox command
      adds up thirty invoices and a spreadsheet in place, copying nothing first.
- [x] A message's directory copied to another mount takes its text and every attachment with it.
- [x] Two attachments of one name, an inline picture and an attached message each have a path that works.
- [x] A search held to one folder answers from it alone; a regex is refused, naming `query`.
- [x] What a search shows of a body goes through the same withholding (07).
- [x] An attachment over the size a mount serves is refused with its size.
