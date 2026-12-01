# 09: A background script follows a public page

**What to build:** A script fetches a public page or JSON from an origin its app was granted, though that site allows no cross-origin reads, and notifies when it changes. It can reach no other origin and no private address. See the spec's "Fetching".

**Blocked by:** 03: One dialler reaches public addresses only; 06: A background script reads the household and notifies while the app is closed

**Status:** done

- [x] `apps.fetch(url)` makes a GET over https to an origin in the served manifest's `connect`, narrowed by the approval while shared. It answers the status, content type, text and final address. Another method, scheme or origin, or an address with credentials in it, is refused with the envelope.
- [x] It sends no cookie, credential or header the script chose. Only text and JSON are returned. Time and decoded size are bounded, so a small compressed answer that grows past the limit is refused.
- [x] Each redirect is judged again against `connect` and 03's dialler, up to a limit. One to an origin not granted, to http or to a private address is refused, and nothing there is contacted.
- [x] A granted origin that resolves to a private address, or to both public and private ones, is refused.
- [x] In a shared app, an origin waiting on an owner's approval is refused. Once approved, it works at the next run.
- [x] With a stand-in network and the fake clock: a script using `apps.fetch` notifies only when the served text is over or under what it looks for. Comparing with an earlier run is 07's.
- [x] Fetched content and full addresses never reach logs, metrics or the errors file.
- [x] The skill teaches the call, its limits, and that no page's JavaScript runs and no login is sent. The skill tests and snapshot pass, and the apps rules state the contract.

## Comments

**Done 2026-11-30.** What later tickets build on:

- **`ScriptFetches.GetAsync(address, granted, ct)`** answers a `ScriptAnswer` and needs no run or person, so 13's check
  can call it with its own grant. A success is `{status, contentType, text, url}`, and any HTTP status is an answer.
- **Codes**: `invalid_argument` covers an address that is not a plain https GET or redirects to such a one, too many
  redirects, and an answer that is the wrong type or too large. `permission_denied` is an origin not granted, or one
  that leads to an address that is not public. `transient_dependency` is a site that did not answer, took too long
  or whose certificate is not believed. The library throws each as `apps.CallError`.
- **XML is fetched as well as text and JSON**, so that a script can read a feed. The ticket named only text and JSON.
- **A second argument is refused, not ignored**, so `apps.fetch(url, { method: 'POST' })` never quietly becomes a GET.
- **The agent string is a generic `Mozilla/5.0 (compatible)`**, naming neither this project nor the deployment.
- **One limit on the total a run fetches is the launcher's** 16 MiB of answers, beside 1 MB a fetch and 200 calls.
  Messages to the runner now escape only what JSON needs, since a page's text used to grow on the way.
- **A granted name that resolves to nothing** is refused as not public (`permission_denied`), because the dialler counts
  no addresses as not public. One whose lookup fails is `transient_dependency`, and no test covers that one.
- **`ArrangedSite`** (tests) is the dialler tests' https server, moved out and serving any names with its own authority.
- **17 rules were each broken on purpose.** 15 were caught at first, and better tests catch the other two. A host
  that only ends in a granted one had been refused anyway, as a name the test network could not resolve. And since
  every test replaced the fetch's registration, none checked that the shipped one uses the dialler, until `AsShipped_…`.
