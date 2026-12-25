---
paths:
  - "Domain/Security/AssertionVerifier.cs"
  - "Domain/Security/AppChannels.cs"
  - "Domain/Security/ForwardedAccount.cs"
  - "Domain/Monitor/ConversationGroup*.cs"
  - "Domain/Monitor/TurnRefusals.cs"
  - "Domain/Monitor/ApprovalRelay.cs"
  - "Domain/Contracts/IAccountStanding.cs"
  - "Infrastructure/Agents/HouseholdAccountStanding.cs"
  - "Infrastructure/Clients/Accounts/AssertionVerifierRegistration.cs"
  - "Observability/OperatorGate.cs"
  - "Agent/App/TopicMintingApi.cs"
  - "McpChannelSignalR/Hubs/SignedInConnectionFilter.cs"
  - "McpChannelTelegram/Services/TelegramAccess.cs"
  - "McpChannelVoice/Services/TranscriptDispatcher.cs"
  - "McpServerSugary/App/Person.cs"
  - "McpServerSugary/Channel/SugaryChannel.cs"
  - "Tests/TestAssertions.cs"
---

# Person assertions

- **Never believe the plain `X-Ziggurat-User`/`-Tenant`/`-Roles`**: anything on the compose network can write them. Apps admit through `AssertionVerifier.AdmitAsync`; a guest is nobody to an app.
- **`chn` keeps an assertion for one route from opening another**: each `forward_auth` names its `?channel=`, the session check signs it, the app checks it. `usage`, `published-apps`, `persons-apps` and `apps` are signed by the service itself, never by a proxy block.
- The agent believes `ChannelMessage.Assertion`, never the notification's `Principal`. **Checked once, as the message arrives**, never when its turn comes up (a turn queued behind a long one would be refused).
- A refusal still answers the channel (`RefusedTurnAnswer` + `StreamComplete`) so nothing waits.
- Messages with `Origin` (fires, wakes, downloads) carry none and are never refused for it (`delegations.md`).
- The one exception: a built app's ask during a check carries a `CheckCallToken` instead, only from the deployment's `apps` endpoint; the two together are refused.

## Disabled members

An assertion is as of when it was signed, so the group asks `IAccountStanding` after verifying, the household's suspension first.

- A standing that cannot be read refuses (`StandingUnreadable`): never says "suspended"/"disabled", **never lets through**.
- **Approvals are held to the same standing** (user's decision, 2026-11-05).
- A monitor without `IAccountStanding` asks nobody: `AddAgent` must register it.
