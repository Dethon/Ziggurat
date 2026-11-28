# 09: Failed writes reach the app's errors

**What to build:** A write that fails in somebody's browser is reported, so the author's agent can fix it. The client library reports a failed write as kind `write` (operation, path, the envelope's code, message and hint). The author's own report keeps them; a member's is reduced to the operation, the mount point (only one the manifest's writes name) and the code. A check's report is kept nowhere, as today. See spec "Runtime errors".

**Blocked by:** 01

**Status:** ready-for-agent

- [ ] `AppErrorReport.Parse` accepts the `write` kind strictly and refuses unknown fields.
- [ ] `AppsRuntimeErrorsTests`: the author's write error keeps its text; a member's is reduced and carries `reduced`; the operator sees an `AppRuntimeError` under the app's household.
- [ ] A check's write error is answered 204 and kept nowhere.
