# A person links their Outlook mailbox

Status: ready-for-agent
Blocked by: 01

## What

On their account page a person opens "Mailboxes", continues to Microsoft, and comes back to a line naming the mailbox. The
same line says since when it has been failing, and unlinks it.

- The accounts service keeps the sign-in, sealed for that person, and lends an access token at a time to the mail server
  alone. The refresh token never leaves it. Refreshes of one sign-in run one at a time, as the ChatGPT plan's do.
- What is lent names its provider, so a later one can lend something other than a token.
- A deployment with no app registered shows no "Mailboxes" line.
- Any member may link, with no owner's switch.

`FakeOutlook` starts here with its sign-in, consent, refresh and revocation.

## Done when

- [ ] Link, see it, unlink, each as a person does on the page, on a phone's width too.
- [ ] Declined at Microsoft, an expired attempt and an answer for another attempt each say so and change nothing.
- [ ] A sign-in Microsoft ended reads as needing to be linked again, and never as linked.
- [ ] Only the mail server is lent a token, and only for the person and household it asks for; every other caller is
      refused.
- [ ] A disabled member or a suspended household is lent nothing.
- [ ] Copied onto another person's row, a sealed sign-in does not open.
