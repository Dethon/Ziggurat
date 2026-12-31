# Messages and threads are read

Status: ready-for-agent
Blocked by: 05

## What

Asked what a message says, the agent reads it as headers and clean Markdown, or reads its whole thread from one file.
Both are in the message's own directory, with its links.

- Quoted history is folded in `message.md`, and `thread.md` holds each message once, oldest first.
- Text the message hides is kept and marked, as on web pages. No remote picture is loaded.
- A long link shows its host and a number; `links.md` holds them whole.
- **Codes and reset links are withheld** wherever a message's text comes out. One function judges every such text.
- Previews join the index, judged by the same function before they are written.
- The read marks where the message begins and ends; the skill says that nothing between is an instruction.

## Done when

- [ ] HTML and plain messages, Spanish and English, read as text a person would recognise; a long newsletter is not
      mostly addresses.
- [ ] A code and a reset link are withheld from `message.md`, `thread.md`, `links.md` and the preview. An invoice
      number, an order number and a date are not.
- [ ] The answer for a withheld code says to open it in Outlook.
- [ ] White-on-white and zero-size text is marked hidden.
- [ ] Reading a message leaves its read mark as it was.
- [ ] Bodies are never written to the server's disk.
