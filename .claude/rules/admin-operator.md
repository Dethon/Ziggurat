---
paths:
  - "Accounts/Admin/HouseholdListAdmin.cs"
  - "Accounts/Admin/HouseholdSuspensionAdmin.cs"
  - "Accounts/Admin/HouseholdAppsFeatureAdmin.cs"
  - "Accounts/Tunnels/ConnectedServersClient.cs"
  - "Dashboard.Client/Pages/Households.razor"
  - "Dashboard.Client/State/Households/**"
  - "Dashboard.Client/Effects/HouseholdsEffect.cs"
  - "Dashboard.Client/Services/HouseholdsAdminService.cs"
  - "Tests/Integration/Accounts/HouseholdListAdminTests.cs"
  - "Tests/Integration/Accounts/HouseholdSuspensionAdminTests.cs"
  - "Tests/Integration/Accounts/HouseholdAppsFeatureAdminTests.cs"
  - "Tests/Unit/Dashboard.Client/Effects/HouseholdsEffectTests.cs"
  - "Tests/Integration/Accounts/SuspensionCoverageTests.cs"
  - "Tests/E2E/Dashboard/HouseholdListE2ETests.cs"
  - "Tests/E2E/Dashboard/DashboardHouseholdFilterE2ETests.cs"
  - "Tests/E2E/Fixtures/DashboardAdminE2EFixture.cs"
---

# The admin API: the operator's households

## The household list

- Connected servers are asked of the agent's relay with `CALLERS__agent` (no new secret); any failure leaves that household's servers **null**, never a failed list. `AgentListingTimeout` stays above the relay's per-server ask.
- A new household's owner gets a **recovery** link, not an invite, so they are listed before using it.
- **No recovery link for the operator** from here: a stolen dashboard session must not become a passkey.

## Suspension

**Nothing is deleted**; the home cannot be suspended. **Every way in reads `Tenant.SuspendedAt` itself** — session check, channel resolution, agent turns and fires, dreaming, tunnels. `SuspensionCoverageTests` places every accounts route; a new one must state its stance.

- **Not stopped by it**: the hub's session refresh and `/accounts/me`, so the agent answers "suspended", not "signed out".
- A one-shot due while suspended is gone on resume (user, 2026-11-05); the Suspend confirmation says so.

## The apps feature

The operator's alone (owners only see it). It saves the owners' features section, so it runs in the household's turn (`admin.md`, "Two owners").
