# Attachments open and bodies are searched

Status: ready-for-agent
Blocked by: 07

## What

"Find the invoice from the plumber and tell me the total" works: words in a body are found, and the PDF opens as any file.

- Attachments are in `attachments/` of the message's own directory, named in `message.md`, and read, shown or copied as files
  elsewhere are.
- `text_search` asks the provider, answers in the mount's own paths, and says when it stopped at the provider's 1,000.

## Done when

- [ ] A PDF, a picture and a recording are each read as they are from another mount; one sandbox command
      adds up thirty invoices and a spreadsheet in place, copying nothing first.
- [ ] A message's directory copied to another mount takes its text and every attachment with it.
- [ ] Two attachments of one name, an inline picture and an attached message each have a path that works.
- [ ] A search held to one folder answers from it alone; a regex is refused, naming `query`.
- [ ] What a search shows of a body goes through the same withholding (07).
- [ ] An attachment over the size a mount serves is refused with its size.
