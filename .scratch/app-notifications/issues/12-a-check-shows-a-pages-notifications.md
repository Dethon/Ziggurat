# 12: A check shows what a page would have sent

**What to build:** When the agent checks an app that notifies, the page acts as though notifications were turned on and sent, and the check report lists them. Nobody is subscribed or notified. This replaces 04's interim refusal. See the spec's "Checks".

**Blocked by:** 04: A viewer turns notifications on and the open page notifies them

**Status:** ready-for-agent

- [ ] In a check, turning notifications on or off and `apps.notify` are judged as real calls are. A refusal is the same envelope, and anything else is answered as mocked.
- [ ] The mock applies only because the check's own call token was verified. Nothing a page sends can turn it on or off.
- [ ] The library takes that answer before it asks for permission or touches the push API. In the checks' browser, with no push service to reach, the switch works, and nothing is reported as a failed request.
- [ ] Within a viewport, status follows what the page did. Each viewport starts with notifications off.
- [ ] The report lists each mocked or refused notification by viewport, from the server's own record, so one sent around the library is listed too. The summary has a line for each, and none changes the exit code.
- [ ] An assertion can read the mocked notifications as it reads the check's writes, once those the page has sent are answered.
- [ ] Tests show that nothing was stored or sent and that no real limit was used. The page limit applies to each viewport, as for writes.
- [ ] The skill teaches the report and what an assertion reads. The skill tests and snapshot pass, and the apps rules are updated.
