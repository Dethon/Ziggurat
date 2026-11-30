# 09: A background script follows a public page

**What to build:** A script fetches a public page or JSON from an origin its app was granted, though that site allows no cross-origin reads, and notifies when it changes. It can reach no other origin and no private address. See the spec's "Fetching".

**Blocked by:** 03: One dialler reaches public addresses only; 06: A background script reads the household and notifies while the app is closed

**Status:** ready-for-agent

- [ ] `apps.fetch(url)` makes a GET over https to an origin in the served manifest's `connect`, narrowed by the approval while shared. It answers the status, content type, text and final address. Another method, scheme or origin, or an address with credentials in it, is refused with the envelope.
- [ ] It sends no cookie, credential or header the script chose. Only text and JSON are returned. Time and decoded size are bounded, so a small compressed answer that grows past the limit is refused.
- [ ] Each redirect is judged again against `connect` and 03's dialler, up to a limit. One to an origin not granted, to http or to a private address is refused, and nothing there is contacted.
- [ ] A granted origin that resolves to a private address, or to both public and private ones, is refused.
- [ ] In a shared app, an origin waiting on an owner's approval is refused. Once approved, it works at the next run.
- [ ] With a stand-in network and the fake clock: a script using `apps.fetch` notifies only when the served text is over or under what it looks for. Comparing with an earlier run is 07's.
- [ ] Fetched content and full addresses never reach logs, metrics or the errors file.
- [ ] The skill teaches the call, its limits, and that no page's JavaScript runs and no login is sent. The skill tests and snapshot pass, and the apps rules state the contract.
