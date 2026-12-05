using System.Net;
using System.Text.Json.Nodes;
using Domain.Apps;
using Domain.DTOs;
using Domain.Tools;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.McpServerTests;

public sealed partial class AppsAsksTests
{
    [Theory]
    [InlineData("""{"text":""}""", "1 to 8000 characters")]
    [InlineData("""{"text":"Hi","stream":true}""", "unknown field 'stream'")]
    [InlineData("""{"text":"Hi","conversation":5}""", "conversation must be a string")]
    [InlineData("""not json""", "not JSON")]
    [InlineData("""{"text":"Hi","schema":{"name":"carbs","schema":[]}}""", "a JSON object")]
    [InlineData("""{"text":"Hi","schema":{"name":"carbs and grams","schema":{}}}""", "letters, digits, _ and -")]
    public async Task AnAskOutsideItsShape_IsAnInvalidArgument_BeforeAnyTurn(string body, string words)
    {
        var host = _apps.Published("glucose", _id);

        using var response = await _apps.AskAsync(host, body, _apps.SessionFor(AppsServer.Her, host));

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        var envelope = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        envelope["errorCode"]!.GetValue<string>().ShouldBe(ToolError.Codes.InvalidArgument);
        envelope["message"]!.GetValue<string>().ShouldContain(words);
        await NothingAskedAsync();
    }

    // As the page wrote it; the reply's JSON is the answer's `value`, never its `text`.
    [Fact]
    public async Task AnAskWithASchema_SendsItAsTheResponseFormat_AndIsAnsweredWithTheReplysJson()
    {
        var host = _apps.Published("glucose", _id);

        var answer = _apps.AskAsync(host, AskForCarbs,
            _apps.SessionFor(AppsServer.Her, host));
        var turn = await NextTurnAsync(_agent);

        turn.ResponseFormat.ShouldNotBeNull();
        turn.ResponseFormat.Name.ShouldBe("carbs");
        turn.ResponseFormat.Schema.GetRawText().ShouldBe(CarbsSchema);

        await SendAsync(turn, ReplyContentType.Text, "Let me look.", "resp_1");
        await SendAsync(turn, ReplyContentType.Text, "{\"grams\":", "resp_2");
        await SendAsync(turn, ReplyContentType.Text, "12}", "resp_2");
        await SendAsync(turn, ReplyContentType.StreamComplete, "", "resp_2", isComplete: true);

        using var response = await answer;
        var body = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();
        response.StatusCode.ShouldBe(HttpStatusCode.OK, body.ToJsonString());
        body["value"]!.ToJsonString().ShouldBe("""{"grams":12}""");
        body["conversation"]!.GetValue<string>().ShouldBe(turn.ConversationId);
        body.ContainsKey("text").ShouldBeFalse();
    }

    // No JSON, or JSON that could not be sent on. The published origin shows it to nobody, the author included.
    [Theory]
    [InlineData(true, "About twelve grams.")]
    [InlineData(false, "About twelve grams.")]
    [InlineData(true, """{"grams":"twelve \ud83d"}""")]
    [InlineData(false, """{"grams":"twelve \ud83d"}""")]
    public async Task AReplyToASchemaThatCannotBeRead_IsAnInvalidReply_ItsWordsOnThePreviewAlone(bool preview, string reply)
    {
        var host = preview ? _apps.Preview("glucose", _id) : _apps.Published("glucose", _id);

        var answer = _apps.AskAsync(host, AskForCarbs,
            _apps.SessionFor(AppsServer.Her, host));
        await ReplyAsync(await NextTurnAsync(_agent), reply);

        using var response = await answer;
        response.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        var body = await response.Content.ReadAsStringAsync();
        var envelope = JsonNode.Parse(body)!.AsObject();
        envelope["errorCode"]!.GetValue<string>().ShouldBe(ToolError.Codes.InvalidReply);
        envelope["retryable"]!.GetValue<bool>().ShouldBeFalse();
        if (preview)
        {
            envelope[AppAsks.ReplyField]!.GetValue<string>().ShouldBe(reply);
        }
        else
        {
            body.ShouldNotContain("twelve");
        }
    }

    // One at the bound is sent whatever the text beside it: the body's own bound never refuses what the two
    // bounds allow.
    [Fact]
    public async Task ASchemaOverItsBound_IsRefusedBeforeAnyTurn_AndOneAtItIsSent()
    {
        var host = _apps.Published("glucose", _id);
        var bound = _apps.Settings.Asks.MaxSchemaBytes;
        var text = new string('\u00e9', _apps.Settings.Asks.MaxTextLength);

        using var over = await _apps.AskAsync(host, AskWithSchemaOf(text, bound + 1), _apps.SessionFor(AppsServer.Her, host));

        over.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        var envelope = JsonNode.Parse(await over.Content.ReadAsStringAsync())!;
        envelope["errorCode"]!.GetValue<string>().ShouldBe(ToolError.Codes.InvalidArgument);
        envelope["message"]!.GetValue<string>().ShouldContain($"over the {bound} bytes");
        await NothingAskedAsync();

        var at = _apps.AskAsync(host, AskWithSchemaOf(text, bound), _apps.SessionFor(AppsServer.Her, host));
        var turn = await NextTurnAsync(_agent);
        await ReplyAsync(turn, "{}");
        (await at).StatusCode.ShouldBe(HttpStatusCode.OK);
        System.Text.Encoding.UTF8.GetByteCount(turn.ResponseFormat!.Schema.GetRawText()).ShouldBe(bound);
    }
}