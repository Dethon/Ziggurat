using System.Text.Json;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace Domain.Extensions;

public static class ChatMessageExtensions
{
    private const string SenderIdKey = "SenderId";
    private const string WorkerCallIdKey = "WorkerCallId";
    private const string AccountIdKey = "AccountId";
    private const string AgentIdKey = "AgentId";
    private const string TimestampKey = "Timestamp";
    private const string MemoryContextKey = "MemoryContext";
    private const string LocationKey = "Location";
    private const string SatelliteIdKey = "SatelliteId";
    private const string SentAsKey = "SentAs";
    private const string RetryOfKey = "RetryOf";
    private const string DismissedAlertKey = "DismissedAlert";
    private const string ConversationContextKey = "ConversationContext";
    private const string ConfigPatchKey = "ConfigPatch";
    private const string ResponseFormatKey = "ResponseFormat";
    private const string AppTurnKey = "AppTurn";
    private const string AttachmentsKey = "Attachments";
    private const string AttachmentChannelIdKey = "AttachmentChannelId";
    private const string AttachmentHouseholdIdKey = "AttachmentHouseholdId";
    private const string SandboxPathsKey = "SandboxPaths";
    private const string LandingFailuresKey = "LandingFailures";
    private const string OfflineServersKey = "OfflineServers";
    private const string FailedTurnKey = "FailedTurn";
    private const string EntryIdKey = "EntryId";
    private const string ModelKey = "Model";
    private const string ExactEffortKey = "ExactEffort";
    private const string InterruptedKey = "Interrupted";
    private const string ContinuationKey = "Continuation";
    private const string SpokenKey = "Spoken";
    private const string CompactionKey = "Compaction";
    private const string SummaryKey = "Summary";
    private const string InheritedKey = "Inherited";
    private const string SideChatKey = "SideChat";
    private const string MainChatsNewsKey = "MainChatsNews";

    extension(ChatMessage message)
    {
        // A copy to name or mark, its contents and properties its own: Clone shares both with what it copies.
        public ChatMessage Copied()
        {
            var copy = message.Clone();
            copy.Contents = [.. message.Contents];
            copy.AdditionalProperties = message.AdditionalProperties is null ? [] : new(message.AdditionalProperties);
            return copy;
        }

        // A message of a turn that failed: the person's words and what they were told instead of an
        // answer, kept so the conversation they come back to shows both (FailedTurns),
        // and never read back by the model. A turn that failed after it said something was answered
        // as far as it got, and only what the person was told is marked.
        public bool IsFailedTurn() =>
            message.AdditionalProperties?.GetValueOrDefault(FailedTurnKey) switch
            {
                true => true,
                JsonElement { ValueKind: JsonValueKind.True } => true,
                _ => false
            };

        public void MarkFailedTurn()
        {
            message.AdditionalProperties ??= [];
            message.AdditionalProperties[FailedTurnKey] = true;
        }

        public void UnmarkFailedTurn() => message.AdditionalProperties?.Remove(FailedTurnKey);

        // A reply cut off before it ended — the person stopped it, or it ran out of room to say more —
        // kept as far as it got and read by the model like anything said. Continue picks it up.
        public bool IsInterrupted() =>
            message.AdditionalProperties?.GetValueOrDefault(InterruptedKey) switch
            {
                true => true,
                JsonElement { ValueKind: JsonValueKind.True } => true,
                _ => false
            };

        public void MarkInterrupted()
        {
            message.AdditionalProperties ??= [];
            message.AdditionalProperties[InterruptedKey] = true;
        }

        public void UnmarkInterrupted() => message.AdditionalProperties?.Remove(InterruptedKey);

        // The hidden ask of a Continue (Continuation): read by the model, never drawn, counted or remembered.
        public bool IsContinuation() =>
            message.AdditionalProperties?.GetValueOrDefault(ContinuationKey) switch
            {
                true => true,
                JsonElement { ValueKind: JsonValueKind.True } => true,
                _ => false
            };

        public void MarkContinuation()
        {
            message.AdditionalProperties ??= [];
            message.AdditionalProperties[ContinuationKey] = true;
        }

        // Said aloud in WebChat's voice mode, so its answer is spoken too (SpokenTurnNote).
        public bool IsSpoken() =>
            message.AdditionalProperties?.GetValueOrDefault(SpokenKey) switch
            {
                true => true,
                JsonElement { ValueKind: JsonValueKind.True } => true,
                _ => false
            };

        public void MarkSpoken()
        {
            message.AdditionalProperties ??= [];
            message.AdditionalProperties[SpokenKey] = true;
        }

        // The person's ask for their conversation's summary (/compact): a turn to its channel like any
        // other, answered by the host with the summary's doing and never by the model, which is asked
        // for the summary alone (ConversationGroup marks it, the chat client reads it off the turn's
        // own message).
        public bool IsCompaction() =>
            message.AdditionalProperties?.GetValueOrDefault(CompactionKey) switch
            {
                true => true,
                JsonElement { ValueKind: JsonValueKind.True } => true,
                _ => false
            };

        public void MarkCompaction()
        {
            message.AdditionalProperties ??= [];
            message.AdditionalProperties[CompactionKey] = true;
        }

        // The summary a conversation is read through (CompactedConversation), which stands for all it covers and
        // is never cut to make room: what is cut of it is in no later summary either.
        public bool IsSummary() => message.AdditionalProperties?.GetValueOrDefault(SummaryKey) is true;

        public void MarkSummary()
        {
            message.AdditionalProperties ??= [];
            message.AdditionalProperties[SummaryKey] = true;
        }

        // A side chat's copy of a message of the main chat it was opened beside (SideChatLine): read by the model, never
        // shown, counted, searched or rewritten there.
        public bool IsInherited() =>
            message.AdditionalProperties?.GetValueOrDefault(InheritedKey) switch
            {
                true => true,
                JsonElement { ValueKind: JsonValueKind.True } => true,
                _ => false
            };

        public void MarkInherited()
        {
            message.AdditionalProperties ??= [];
            message.AdditionalProperties[InheritedKey] = true;
        }

        public void UnmarkInherited() => message.AdditionalProperties?.Remove(InheritedKey);

        // The host's heading over what went on in the main chat between two messages of a side chat (SideChatLine). It
        // has no words of its own: they are the decoration's.
        public bool IsMainChatsNews() =>
            message.AdditionalProperties?.GetValueOrDefault(MainChatsNewsKey) switch
            {
                true => true,
                JsonElement { ValueKind: JsonValueKind.True } => true,
                _ => false
            };

        public void MarkMainChatsNews()
        {
            message.AdditionalProperties ??= [];
            message.AdditionalProperties[MainChatsNewsKey] = true;
        }

        // The message's own name in its conversation, given as it is stored: how a page addresses one
        // message to rewrite or fork from. Not MessageId, which is the provider's per-call response id
        // that approvals and the stream's bubbles are keyed by.
        public string? GetEntryId() =>
            message.AdditionalProperties?.GetValueOrDefault(EntryIdKey) switch
            {
                string s => s,
                JsonElement { ValueKind: JsonValueKind.String } je => je.GetString(),
                _ => null
            };

        public void SetEntryId(string entryId)
        {
            message.AdditionalProperties ??= [];
            message.AdditionalProperties[EntryIdKey] = entryId;
        }

        // The model the turn ran on, as the agent resolved it: on each of the turn's own messages as
        // it starts, and on every reply message it kept.
        public string? GetModel() =>
            message.AdditionalProperties?.GetValueOrDefault(ModelKey) switch
            {
                string s => s,
                JsonElement { ValueKind: JsonValueKind.String } je => je.GetString(),
                _ => null
            };

        public void SetModel(string? model)
        {
            if (model is null)
            {
                message.AdditionalProperties?.Remove(ModelKey);
                return;
            }

            message.AdditionalProperties ??= [];
            message.AdditionalProperties[ModelKey] = model;
        }

        // The effort the turn was asked at, where that goes by a name of its own (minimal, max,
        // persistent), as the agent resolved it and beside the model: what a later request reads to
        // tell which turns were worked persistently (PersistentTurnNote). A turn at an effort the
        // library names keeps none.
        public string? GetExactEffort() =>
            message.AdditionalProperties?.GetValueOrDefault(ExactEffortKey) switch
            {
                string s => s,
                JsonElement { ValueKind: JsonValueKind.String } je => je.GetString(),
                _ => null
            };

        public void SetExactEffort(string? effort)
        {
            if (effort is null)
            {
                message.AdditionalProperties?.Remove(ExactEffortKey);
                return;
            }

            message.AdditionalProperties ??= [];
            message.AdditionalProperties[ExactEffortKey] = effort;
        }

        // The call that handed a worker this message, on the worker's own line: what the worker did for
        // it is drawn inside that call.
        public string? GetWorkerCallId() =>
            message.AdditionalProperties?.GetValueOrDefault(WorkerCallIdKey) switch
            {
                string s => s,
                JsonElement { ValueKind: JsonValueKind.String } je => je.GetString(),
                _ => null
            };

        public void SetWorkerCallId(string? callId)
        {
            if (callId is null)
            {
                return;
            }

            message.AdditionalProperties ??= [];
            message.AdditionalProperties[WorkerCallIdKey] = callId;
        }

        public string? GetSenderId()
        {
            var value = message.AdditionalProperties?.GetValueOrDefault(SenderIdKey);
            return value switch
            {
                string s => s,
                JsonElement { ValueKind: JsonValueKind.String } je => je.GetString(),
                _ => null
            };
        }

        public void SetSenderId(string? senderId)
        {
            if (senderId is null)
            {
                return;
            }

            message.AdditionalProperties ??= [];
            message.AdditionalProperties[SenderIdKey] = senderId;
        }

        // The account a model call made for this message is billed to: the one named on the message
        // itself — a request no turn is behind, as memory's extraction — else the account its turn
        // acts for, off the turn's context. None for the guest and nobody.
        public string? GetAccountId() =>
            message.AdditionalProperties?.GetValueOrDefault(AccountIdKey) switch
            {
                string s => s,
                JsonElement { ValueKind: JsonValueKind.String } je => je.GetString(),
                _ => message.GetConversationContext()?.Principal?.Account?.UserId
            };

        public void SetAccountId(string accountId)
        {
            message.AdditionalProperties ??= [];
            message.AdditionalProperties[AccountIdKey] = accountId;
        }

        // The agent a request no agent's publisher sends is made for (memory's extraction), so its
        // usage is billed to that agent rather than to none.
        public string? GetAgentId() =>
            message.AdditionalProperties?.GetValueOrDefault(AgentIdKey) switch
            {
                string s => s,
                JsonElement { ValueKind: JsonValueKind.String } je => je.GetString(),
                _ => null
            };

        public void SetAgentId(string agentId)
        {
            message.AdditionalProperties ??= [];
            message.AdditionalProperties[AgentIdKey] = agentId;
        }

        public string? GetLocation()
        {
            var value = message.AdditionalProperties?.GetValueOrDefault(LocationKey);
            return value switch
            {
                string s => s,
                JsonElement { ValueKind: JsonValueKind.String } je => je.GetString(),
                _ => null
            };
        }

        public void SetLocation(string? location)
        {
            if (string.IsNullOrWhiteSpace(location))
            {
                return;
            }

            message.AdditionalProperties ??= [];
            message.AdditionalProperties[LocationKey] = location;
        }

        public string? GetSentAs()
        {
            var value = message.AdditionalProperties?.GetValueOrDefault(SentAsKey);
            return value switch
            {
                string s => s,
                JsonElement { ValueKind: JsonValueKind.String } je => je.GetString(),
                _ => null
            };
        }

        public void SetSentAs(string? sentAs)
        {
            if (string.IsNullOrWhiteSpace(sentAs))
            {
                return;
            }

            message.AdditionalProperties ??= [];
            message.AdditionalProperties[SentAsKey] = sentAs;
        }

        // The failed message this one says again, by its entry id or the id it was sent under. The request's alone:
        // the message kept on the line has taken that one's place and says nothing of it (TurnOnLine).
        public string? GetRetryOf() =>
            message.AdditionalProperties?.GetValueOrDefault(RetryOfKey) switch
            {
                string name => name,
                JsonElement { ValueKind: JsonValueKind.String } je => je.GetString(),
                _ => null
            };

        public void SetRetryOf(string? retryOf)
        {
            if (string.IsNullOrWhiteSpace(retryOf))
            {
                message.AdditionalProperties?.Remove(RetryOfKey);
                return;
            }

            message.AdditionalProperties ??= [];
            message.AdditionalProperties[RetryOfKey] = retryOf;
        }

        public string? GetSatelliteId()
        {
            var value = message.AdditionalProperties?.GetValueOrDefault(SatelliteIdKey);
            return value switch
            {
                string s => s,
                JsonElement { ValueKind: JsonValueKind.String } je => je.GetString(),
                _ => null
            };
        }

        public void SetSatelliteId(string? satelliteId)
        {
            if (string.IsNullOrWhiteSpace(satelliteId))
            {
                return;
            }

            message.AdditionalProperties ??= [];
            message.AdditionalProperties[SatelliteIdKey] = satelliteId;
        }

        public string? GetDismissedAlert()
        {
            var value = message.AdditionalProperties?.GetValueOrDefault(DismissedAlertKey);
            return value switch
            {
                string s => s,
                JsonElement { ValueKind: JsonValueKind.String } je => je.GetString(),
                _ => null
            };
        }

        public void SetDismissedAlert(string? dismissedAlert)
        {
            if (string.IsNullOrWhiteSpace(dismissedAlert))
            {
                return;
            }

            message.AdditionalProperties ??= [];
            message.AdditionalProperties[DismissedAlertKey] = dismissedAlert;
        }

        public DateTimeOffset? GetTimestamp()
        {
            return ParseTimestamp(message.AdditionalProperties?.GetValueOrDefault(TimestampKey));
        }

        public void SetTimestamp(DateTimeOffset? timestamp)
        {
            if (timestamp is null)
            {
                return;
            }

            message.AdditionalProperties ??= [];
            message.AdditionalProperties[TimestampKey] = timestamp.Value;
        }

        public MemoryContext? GetMemoryContext()
        {
            var value = message.AdditionalProperties?.GetValueOrDefault(MemoryContextKey);
            return value switch
            {
                MemoryContext context => context,
                JsonElement je => je.Deserialize<MemoryContext>(),
                _ => null
            };
        }

        public void SetMemoryContext(MemoryContext? context)
        {
            if (context is null)
            {
                return;
            }

            message.AdditionalProperties ??= [];
            message.AdditionalProperties[MemoryContextKey] = context;
        }

        // What a message sent in a side chat carries of the main chat, as it stood when it was sent.
        public SideChatNote? GetSideChat()
        {
            var value = message.AdditionalProperties?.GetValueOrDefault(SideChatKey);
            return value switch
            {
                SideChatNote note => note,
                JsonElement je => je.Deserialize<SideChatNote>(ChannelProtocol.SerializerOptions),
                _ => null
            };
        }

        public void SetSideChat(SideChatNote? note)
        {
            if (note is null)
            {
                return;
            }

            message.AdditionalProperties ??= [];
            message.AdditionalProperties[SideChatKey] = note;
        }

        public ConversationContext? GetConversationContext()
        {
            var value = message.AdditionalProperties?.GetValueOrDefault(ConversationContextKey);
            return value switch
            {
                ConversationContext context => context,
                JsonElement je => je.Deserialize<ConversationContext>(ChannelProtocol.SerializerOptions),
                _ => null
            };
        }

        public void SetConversationContext(ConversationContext? context)
        {
            if (context is null)
            {
                return;
            }

            message.AdditionalProperties ??= [];
            message.AdditionalProperties[ConversationContextKey] = context;
        }

        // Whose message this is, as a client tells its own from others': the account a person's own
        // turn acted for where its channel knew one, since the sender is only the name the account
        // goes by; otherwise the sender. A fire's message is nobody's own, whoever it runs as.
        public string? GetAuthorId() =>
            message.GetConversationContext() is { OriginKind: null, Principal.Account: { } account }
                ? account.UserId
                : message.GetSenderId();

        // The model the turn this message started asked for: its own config patch, or — for a
        // worker's request, which carries none — its parent turn's, off the context stamped on it.
        // What every Jev use hands the judge's client, which sends nothing for the local box.
        public string? GetTurnModel() =>
            message.GetConfigPatch()?.Model ?? message.GetConversationContext()?.ConfigPatchModel;

        public AgentConfigPatch? GetConfigPatch()
        {
            var value = message.AdditionalProperties?.GetValueOrDefault(ConfigPatchKey);
            return value switch
            {
                AgentConfigPatch patch => patch,
                JsonElement je => je.Deserialize<AgentConfigPatch>(ChannelProtocol.SerializerOptions),
                _ => null
            };
        }

        public void SetConfigPatch(AgentConfigPatch? patch)
        {
            if (patch is null)
            {
                return;
            }

            message.AdditionalProperties ??= [];
            message.AdditionalProperties[ConfigPatchKey] = patch;
        }

        // Read by the agent off the turn's own user message only. A persisted message keeps it as
        // the record of what that turn asked for, and a later turn never looks back for one.
        public ResponseFormat? GetResponseFormat()
        {
            var value = message.AdditionalProperties?.GetValueOrDefault(ResponseFormatKey);
            return value switch
            {
                ResponseFormat format => format,
                JsonElement je => je.Deserialize<ResponseFormat>(ChannelProtocol.SerializerOptions),
                _ => null
            };
        }

        public void SetResponseFormat(ResponseFormat? format)
        {
            if (format is null)
            {
                return;
            }

            message.AdditionalProperties ??= [];
            message.AdditionalProperties[ResponseFormatKey] = format;
        }

        // Read off the turn's own user message only, as its response format is: the agent answers with the
        // app's instructions and no tools, and memory reads and writes nothing of it.
        public AppTurn? GetAppTurn()
        {
            var value = message.AdditionalProperties?.GetValueOrDefault(AppTurnKey);
            return value switch
            {
                AppTurn app => app,
                JsonElement je => je.Deserialize<AppTurn>(ChannelProtocol.SerializerOptions),
                _ => null
            };
        }

        // Whether the message carries an app turn at all, whatever it says: what keeps an app's words out
        // of memory asks this, so a stamp it cannot read still keeps them out.
        public bool IsAppTurn() => message.AdditionalProperties?.ContainsKey(AppTurnKey) == true;

        public void SetAppTurn(AppTurn? app)
        {
            if (app is null)
            {
                return;
            }

            message.AdditionalProperties ??= [];
            message.AdditionalProperties[AppTurnKey] = app;
        }

        // References, never bytes: this is what the persisted message carries, so a history read
        // costs the same whether or not files were sent (ADR 0020).
        public IReadOnlyList<AttachmentReference>? GetAttachments() =>
            GetList<AttachmentReference>(message, AttachmentsKey);

        public void SetAttachments(IReadOnlyList<AttachmentReference>? attachments) =>
            SetList(message, AttachmentsKey, attachments);

        // Which channel can still get the bytes. Hydration reads it to know who to ask; the
        // reference itself stays transport-neutral.
        public string? GetAttachmentChannelId()
        {
            var value = message.AdditionalProperties?.GetValueOrDefault(AttachmentChannelIdKey);
            return value switch
            {
                string s => s,
                JsonElement { ValueKind: JsonValueKind.String } je => je.GetString(),
                _ => null
            };
        }

        public void SetAttachmentChannelId(string? channelId)
        {
            if (string.IsNullOrWhiteSpace(channelId))
            {
                return;
            }

            message.AdditionalProperties ??= [];
            message.AdditionalProperties[AttachmentChannelIdKey] = channelId;
        }

        // Whose connection of that channel took them, for a household's own server: two households'
        // servers of one name each keep their own files. None for a channel serving every household.
        public string? GetAttachmentHouseholdId()
        {
            var value = message.AdditionalProperties?.GetValueOrDefault(AttachmentHouseholdIdKey);
            return value switch
            {
                string s => s,
                JsonElement { ValueKind: JsonValueKind.String } je => je.GetString(),
                _ => null
            };
        }

        public void SetAttachmentHouseholdId(string? householdId)
        {
            if (string.IsNullOrWhiteSpace(householdId))
            {
                return;
            }

            message.AdditionalProperties ??= [];
            message.AdditionalProperties[AttachmentHouseholdIdKey] = householdId;
        }

        // Where this turn's attachments landed in the agent's sandbox. Metadata rather than text
        // for the same reason the references are: the model is told on the way out, and the
        // transcript a person reads must not grow an internal path. It outlives hydration, so a
        // later turn can still act on the file after the bytes stop being sent.
        public IReadOnlyList<string>? GetSandboxPaths() => GetList<string>(message, SandboxPathsKey);

        public void SetSandboxPaths(IReadOnlyList<string>? paths) =>
            SetList(message, SandboxPathsKey, paths);

        // The files this turn could not put in the sandbox, by the names the person used. Recorded
        // beside the landed paths so the turn's record is complete, but spoken only within the
        // hydration distance: past it the model has neither the bytes nor the file, and a notice
        // about neither is noise.
        public IReadOnlyList<string>? GetLandingFailures() =>
            GetList<string>(message, LandingFailuresKey);

        public void SetLandingFailures(IReadOnlyList<string>? fileNames) =>
            SetList(message, LandingFailuresKey, fileNames);

        // The household's servers that were not connected when this turn started, by the names the
        // agent's definition gives them. Set by the agent on every turn it runs, so a message run
        // again after one came back loses the name rather than keeping it.
        public IReadOnlyList<string>? GetOfflineServers() => GetList<string>(message, OfflineServersKey);

        public void SetOfflineServers(IReadOnlyList<string> serverNames)
        {
            message.AdditionalProperties?.Remove(OfflineServersKey);
            SetList(message, OfflineServersKey, serverNames);
        }
    }

    // The three list-valued properties are read and written the same way: the list itself on the
    // turn that set it, a JSON element on a turn that read the message back from the store, and an
    // empty list recorded as nothing at all rather than as an empty entry.
    private static IReadOnlyList<T>? GetList<T>(ChatMessage message, string key) =>
        message.AdditionalProperties?.GetValueOrDefault(key) switch
        {
            IReadOnlyList<T> list => list,
            JsonElement je => je.Deserialize<IReadOnlyList<T>>(ChannelProtocol.SerializerOptions),
            _ => null
        };

    private static void SetList<T>(ChatMessage message, string key, IReadOnlyList<T>? values)
    {
        if (values is null or { Count: 0 })
        {
            return;
        }

        message.AdditionalProperties ??= [];
        message.AdditionalProperties[key] = values;
    }

    extension(ChatResponseUpdate update)
    {
        public void SetTimestamp(DateTimeOffset timestamp)
        {
            update.AdditionalProperties ??= [];
            update.AdditionalProperties[TimestampKey] = timestamp;
        }
    }

    extension(AgentResponseUpdate update)
    {
        public DateTimeOffset? GetTimestamp()
        {
            return ParseTimestamp(update.AdditionalProperties?.GetValueOrDefault(TimestampKey));
        }
    }

    private static DateTimeOffset? ParseTimestamp(object? value)
    {
        return value switch
        {
            DateTimeOffset dto => dto,
            string s when DateTimeOffset.TryParse(s, out var parsed) => parsed,
            JsonElement { ValueKind: JsonValueKind.String } je
                when DateTimeOffset.TryParse(je.GetString(), out var parsed) => parsed,
            _ => null
        };
    }
}