# A draft is sent once the person says yes

Status: ready-for-agent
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

- [ ] The card in WebChat and on Telegram shows the whole of a short message, and says how much of a long one it leaves
      out.
- [ ] A recipient the model did not mention is on the card all the same.
- [ ] Whitelisted, remembered and waived, it still asks.
- [ ] Edited between the question and the yes, here or in Outlook, it is not sent and the agent is told why.
- [ ] A `./send` that reaches the server without having been asked about is refused.
- [ ] Refused or unanswered, nothing is sent and the draft is where it was.
- [ ] Sent once: an answer lost on the way is reported as unknown, never tried again unasked.
