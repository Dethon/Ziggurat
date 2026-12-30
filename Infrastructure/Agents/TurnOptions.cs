using Domain.Agents;
using Domain.Conversations;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.Tools.FileSystem;
using Infrastructure.Agents.ChatClients;
using Infrastructure.Agents.Mcp;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Infrastructure.Agents;

// What a turn is told and may call, and whether that reaches the conversation it is in (ConversationFileSystem).
internal sealed record TurnSurface(IList<AITool> Tools, string Instructions, bool MountsItsConversation);

// A turn's chat options: whatever is one turn's alone rides them, since the chat client is shared.
internal sealed class TurnOptions(string agentName, ILogger? logger)
{
    public ChatClientAgentRunOptions Build(
        TurnSurface surface, ConversationContext? conversationContext, TurnConfig turnConfig,
        TurnSteering? steering, MockedWrites? mocked, Action<AgentResponseUpdate> saysBeside)
    {
        return new ChatClientAgentRunOptions(new ChatOptions
        {
            ModelId = turnConfig.ModelOverride,
            Tools = surface.Tools,
            Instructions = surface.Instructions,
            // The summary is asked for because an OpenAI model on the Responses wire returns its
            // reasoning encrypted and empty without one; providers OpenRouter translates stream
            // theirs regardless, so this is what makes reasoning visible at all on that wire.
            Reasoning = turnConfig.Effort is not { Effort: var effort }
                ? null
                : new ReasoningOptions
                {
                    Effort = effort,
                    Output = effort == ReasoningEffort.None
                        ? null
                        : ReasoningOutput.Summary
                },
            ResponseFormat = turnConfig.ResponseFormat is { } format
                ? ChatResponseFormat.ForJsonSchema(format.Schema, format.Name)
                : null,
            AdditionalProperties = BuildTurnProperties(surface, conversationContext, turnConfig, steering, mocked, saysBeside)
        });
    }

    private AdditionalPropertiesDictionary BuildTurnProperties(
        TurnSurface surface, ConversationContext? conversationContext, TurnConfig turnConfig, TurnSteering? steering,
        MockedWrites? mocked, Action<AgentResponseUpdate> saysBeside)
    {
        var properties = BuildConversationContextProperties(conversationContext);
        // Where a call that runs a worker says what the worker does (WorkerActivity), and the chat client
        // that its conversation is being summarised, on this turn's options alone: a worker's steps go
        // into the reply of the turn that ran it.
        properties[BesideReplyContent.OptionsKey] = saysBeside;
        if (surface.MountsItsConversation)
        {
            properties[ConversationFileSystem.OptionsKey] = true;
        }

        // Where the tool loop reads it after each call, on this turn's options alone.
        if (steering is not null)
        {
            properties[TurnSteering.OptionsKey] = steering;
        }

        // The format a channel asks for is always strict: it parses the answer, so a hint is not
        // enough. The chat client reads this to send the schema strict and as written.
        if (turnConfig.ResponseFormat is not null)
        {
            properties[OpenRouterRequestOptions.StrictResponseFormatKey] = true;
        }

        // A level the library has no member for goes by its OpenRouter name; the options carry its nearest member.
        if (turnConfig.Effort is { OpenRouterName: { } name })
        {
            properties[OpenRouterRequestOptions.ExactReasoningEffortKey] = name;
        }

        // Nobody may be asked about an app's calls: the approval client refuses each that would be.
        if (turnConfig.App is not null)
        {
            properties[ToolApprovalChatClient.AsksNobodyKey] = true;

            // A check's ask writes nowhere: its file tools judge each write and make it nowhere (MockedWrites). Only
            // on an app's ask, the one turn a check makes.
            if (mocked is not null)
            {
                properties[MockedWrites.Key] = mocked;
            }
        }

        return properties;
    }

    // The 2026-07-28 protocol dropped MCP sessions: a server may no longer treat connection or
    // process identity as a proxy for conversation continuity, so every tools/call has to carry
    // its own context. The property bag is therefore built unconditionally -- an absent context
    // is a defect, not a mode.
    //
    // It is reported rather than thrown, deliberately. The context is metadata that only some
    // downstream servers consume (Library search scoping, WebSearch browser sessions); the LLM
    // turn itself does not need it. Throwing would trade a degraded tool call for a dead
    // user-facing turn, and it would do so on the whole of McpAgent, whose non-channel callers
    // (harnesses, benchmarks, any future non-channel trigger) legitimately run without one.
    // What this task exists to prevent is the SILENT omission, and an error log fixes that.
    private AdditionalPropertiesDictionary BuildConversationContextProperties(ConversationContext? conversationContext)
    {
        if (conversationContext is null)
        {
            logger?.LogError(
                "Agent '{AgentName}' ran without a ConversationContext; MCP tool calls in this run carry no '{MetaKey}' _meta",
                agentName, ChannelProtocol.ConversationContextMetaKey);
            return [];
        }

        return new AdditionalPropertiesDictionary { [ConversationContextMeta.OptionsKey] = conversationContext };
    }
}