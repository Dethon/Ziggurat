---
paths:
  - "Accounts/Admin/HouseholdListAdmin.cs"
  - "Accounts/Admin/HouseholdSuspensionAdmin.cs"
  - "Accounts/Admin/HouseholdAppsFeatureAdmin.cs"
  - "Accounts/Tunnels/ConnectedServersClient.cs"
  - "Dashboard.Client/**/Households*"
  - "Tests/Integration/Accounts/SuspensionCoverageTests.cs"
---

# The admin API: the operator's households

- The agent's relay not answering leaves a household's servers **null**, never a failed list.
- No recovery link for the operator from here: a stolen dashboard session must not become a passkey.
- The apps feature is the operator's alone; owners only see it. It saves the owners' features section, so it takes the household's turn (`admin.md`, "Two owners").

## Suspension

**Nothing is deleted**; the home cannot be suspended. **Every way in reads `Tenant.SuspendedAt` itself.**

- **Not stopped by it**: the hub's session refresh and `/accounts/me`, so the agent answers "suspended", not "signed out".
- A one-shot due while suspended is gone on resume (user's decision, 2026-11-05).
