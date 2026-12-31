using System.Text.Json;
using System.Text.Json.Nodes;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.Tools.FileSystem;
using Infrastructure.Agents.ChatClients;
using Microsoft.Extensions.AI;
using Shouldly;
using Tests.Integration.Fixtures;
using Tests.Unit.Infrastructure.Helpers;
using static Tests.Unit.Infrastructure.Helpers.ToolApprovalResponseFactory;

namespace Tests.Integration.Mail;

// A file tool as a turn of Ana's runs it over the mounts a session holds, with the client that asks its person before.
internal static class AskedTurn
{
    // Whitelisted and waived, as any other call would run unasked.
    public static async Task<JsonNode> RunAsync(MailServer server, Person person, string tool, Dictionary<string, object?> arguments) =>
        await RunAsync(await server.MountsAsync(), MailServer.TurnOf(MailServer.Ana), person, tool, arguments);

    public static async Task<JsonNode> RunAsync(
        IVirtualFileSystemRegistry mounts, ConversationContext turn, Person person, string tool, Dictionary<string, object?> arguments)
    {
        var model = new FakeChatClient();
        // As they come from a model: text and structure alike are JSON.
        model.SetNextResponse(CreateToolCallResponse(FileSystemToolFeature.Callable(tool), "call-1",
            arguments.ToDictionary(argument => argument.Key, argument => (object?)JsonSerializer.SerializeToElement(argument.Value))));
        var answer = await new ToolApprovalChatClient(model, person, "conversation-1", ["*"]).GetResponseAsync(
            [new ChatMessage(ChatRole.User, "do it")],
            new ChatOptions
            {
                Tools = [.. new FileSystemToolFeature(mounts).GetTools(new FeatureConfig())],
                AdditionalProperties = new() { ["ConversationContext"] = turn }
            });
        var result = answer.Messages.SelectMany(message => message.Contents).OfType<FunctionResultContent>().ShouldHaveSingleItem().Result!.ToString()!;
        return result.StartsWith('{') ? JsonNode.Parse(result)! : JsonValue.Create(result);
    }
}

// `meanwhile`: what happens between the question and its answer.
internal sealed class Person(ToolApprovalResult answer, Func<Task>? meanwhile = null) : IToolApprovalHandler
{
    public List<ToolApprovalRequest> Asked { get; } = [];

    public CallPreview Shown => Asked[^1].Shows.ShouldNotBeNull();

    public string? Fact(string name) => Shown.Facts.SingleOrDefault(fact => fact.Name == name)?.Value;

    public async Task<ToolApprovalResult> RequestApprovalAsync(ApprovalAsk ask, CancellationToken cancellationToken)
    {
        Asked.AddRange(ask.Requests);
        if (meanwhile is not null)
        {
            await meanwhile();
        }

        return answer;
    }

    public Task<bool> AreApprovalsWaivedAsync(string conversationId, ConversationContext? turn, CancellationToken cancellationToken) =>
        Task.FromResult(true);
}