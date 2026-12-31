# A draft is sent once the person says yes

Status: done
Blocked by: 03, 11

## What

`./send` in a draft's directory sends it. The person sees who it goes to, its subject, text and attachments, says yes, and it goes.

- The agent reads the draft itself for the card; the model's call says only which draft.
- The call carries a digest of what was shown, and the server refuses a draft that has changed since, and a call with no
  digest.
- Always asked (03), on a schedule's turn too, on the channel it delivers to. Telegram waits two minutes, so such a turn
  reports first and asks last; the skill says so.
- Workers, built apps' asks and turns spoken to a satellite cannot send: they leave the draft and say so.

## Done when

- [x] The card in WebChat and on Telegram shows the whole of a short message, and says how much of a long one it leaves
      out.
- [x] A recipient the model did not mention is on the card all the same.
- [x] Whitelisted, remembered and waived, it still asks.
- [x] Edited between the question and the yes, here or in Outlook, it is not sent and the agent is told why.
- [x] A `./send` that reaches the server without having been asked about is refused.
- [x] Refused or unanswered, nothing is sent and the draft is where it was.
- [x] Sent once: an answer lost on the way is reported as unknown, never tried again unasked.

## Seen on the real Outlook, 2026-12-31

- A draft sent keeps its id, is a draft no more within the second, and is among the sent items by the same key.
- One to nobody is refused with `ErrorMissingRecipients`, a message that is no draft with `ErrorSendAsDenied`.
- Outlook takes a message it then will not deliver: the test account's own, being new, came back as `Undeliverable` from
  postmaster (`5.7.520`, taken for spam). The answer to `./send` says where that shows.

Not seen: one arriving, since Outlook's filter stopped all but one of what the test account sent, and suspended it after four.
