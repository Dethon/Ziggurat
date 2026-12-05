using Domain.Agents;
using Domain.Conversations;
using Domain.DTOs.Channel;
using Domain.Extensions;
using Microsoft.Extensions.AI;
using Shouldly;

namespace Tests.Integration.StateManagers;

public partial class RedisThreadStateStoreTests
{
    [Fact]
    public async Task GetHistoryAsync_ProjectsTheStoredConversation()
    {
        var store = NewStore();
        await store.AppendMessagesAsync(HistoryKey("agent-hist", 900),
        [
            new ChatMessage(ChatRole.User, "hello there"),
            new ChatMessage(ChatRole.Assistant, "hi, how can I help?")
        ]);

        var history = await store.GetHistoryAsync("agent-hist", 900, 0);

        history.Select(h => h.Content).ShouldBe(["hello there", "hi, how can I help?"]);
    }

    [Fact]
    public async Task GetHistoryAsync_NamesEveryMessageByItsEntryId()
    {
        var store = NewStore();
        var stamped = new ChatMessage(ChatRole.User, "hello there");
        stamped.SetEntryId("entry-1");
        var legacy = new ChatMessage(ChatRole.Assistant, "hi, how can I help?");
        var key = HistoryKey("agent-entry", 904);
        await store.AppendMessagesAsync(key, [stamped, legacy]);

        var history = await store.GetHistoryAsync("agent-entry", 904, 0);

        var stored = (await store.GetMessagesAsync(key))!;
        history.Select(h => h.EntryId).ShouldBe(["entry-1", HistoryEntries.IdAt(stored, 1)]);
    }

    // The rejection is the tool's result and the model says nothing more: read back as text alone, a
    // reload showed the question with no answer under it.
    [Fact]
    public async Task GetHistoryAsync_ATurnEndedByARejectedApproval_ReadsBackAsALineSayingSo()
    {
        var store = NewStore();
        var call = new FunctionCallContent("call-1", "mcp__websearch__web_browse");
        await store.AppendMessagesAsync(HistoryKey("agent-rejected", 903),
        [
            new ChatMessage(ChatRole.User, "log in as me and read the page"),
            new ChatMessage(ChatRole.Assistant, [call]),
            new ChatMessage(ChatRole.Tool,
                [new FunctionResultContent("call-1", ApprovalRejection.ResultFor("mcp__websearch__web_browse"))])
        ]);

        var history = await store.GetHistoryAsync("agent-rejected", 903, 0);

        history.Count.ShouldBe(2);
        var line = history[1];
        line.Role.ShouldBe("assistant");
        line.Content.ShouldBe(ApprovalRejection.Line("mcp__websearch__web_browse"));
        line.Content.ShouldContain("web_browse");
    }

    [Fact]
    public async Task GetHistoryAsync_AMessageWithAttachmentsAndNoText_SurvivesTheRead()
    {
        var store = NewStore();
        var message = new ChatMessage(ChatRole.User, "");
        message.SetAttachments([
            new AttachmentReference
            {
                Id = "901-0/abc", FileName = "photo.png", MediaType = "image/png", SizeBytes = 4
            }
        ]);

        await store.AppendMessagesAsync(HistoryKey("agent-attach", 901), [message]);

        var read = (await store.GetHistoryAsync("agent-attach", 901, 0)).ShouldHaveSingleItem();
        read.Content.ShouldBeNullOrEmpty();
        read.Attachments!.Single().FileName.ShouldBe("photo.png");
    }

    [Fact]
    public async Task GetHistoryAsync_ProjectsAttachmentsAlongsideTheText()
    {
        var store = NewStore();
        var message = new ChatMessage(ChatRole.User, "what is in this?");
        message.SetAttachments([
            new AttachmentReference
            {
                Id = "902-0/def", FileName = "scan.pdf", MediaType = "application/pdf", SizeBytes = 9
            }
        ]);

        await store.AppendMessagesAsync(HistoryKey("agent-attach-text", 902), [message]);

        var read = (await store.GetHistoryAsync("agent-attach-text", 902, 0)).ShouldHaveSingleItem();
        read.Content.ShouldBe("what is in this?");
        read.Attachments!.Single().MediaType.ShouldBe("application/pdf");
    }

    // A fire's message is nobody's own, whoever's account it runs as; one from a channel that knows no
    // account is read back under its sender.
    [Fact]
    public async Task GetHistoryAsync_APersonsOwnMessage_IsReadBackUnderTheAccountItActedFor()
    {
        var store = NewStore();
        var account = new Account("t-1", "u-1");
        var own = Sent("hello", "Fran", new ConversationContext(
            "jack", "903:0", "Fran", new ReplyTarget("signalr", "903:0"),
            Principal: new Principal("signalr", "u-1", account)));
        var fire = Sent("check my orders", "scheduler", new ConversationContext(
            "jack", "903:0", "fran", new ReplyTarget("signalr", "903:0"),
            OriginKind: MessageOriginKind.Schedule, Principal: new Principal("signalr", "u-1", account)));
        var telegram = Sent("hola", "FranTG", new ConversationContext(
            "jack", "903:0", "FranTG", new ReplyTarget("telegram", "903:0")));

        await store.AppendMessagesAsync(HistoryKey("agent-sender", 903), [own, fire, telegram]);

        (await store.GetHistoryAsync("agent-sender", 903, 0)).Select(h => h.SenderId)
            .ShouldBe(["u-1", "scheduler", "FranTG"]);
    }

    [Fact]
    public async Task GetHistoryAsync_APersonsMessage_CarriesTheNameItWasSentUnder()
    {
        var store = NewStore();
        var own = Sent("hello", "Fran", new ConversationContext(
            "jack", "904:0", "Fran", new ReplyTarget("signalr", "904:0"),
            Principal: new Principal("signalr", "u-1", new Account("t-1", "u-1"))));

        await store.AppendMessagesAsync(HistoryKey("agent-sender-name", 904), [own]);

        (await store.GetHistoryAsync("agent-sender-name", 904, 0)).Single().SenderName.ShouldBe("Fran");
    }

    private static ChatMessage Sent(string text, string sender, ConversationContext context)
    {
        var message = new ChatMessage(ChatRole.User, text);
        message.SetSenderId(sender);
        message.SetConversationContext(context);
        return message;
    }

    [Fact]
    public async Task GetHistoryAsync_AFailedTurnsAnswer_IsShownAsAnError()
    {
        var store = NewStore();
        var asked = new ChatMessage(ChatRole.User, "Hola");
        var told = new ChatMessage(ChatRole.Assistant, "OpenRouter refused your household's key.");
        asked.MarkFailedTurn();
        told.MarkFailedTurn();
        await store.AppendMessagesAsync(HistoryKey("agent-failed", 590), [asked, told]);

        var history = await store.GetHistoryAsync("agent-failed", 590, 0);

        history.Select(h => (h.Content, h.IsError)).ShouldBe(
            [("Hola", false), ("OpenRouter refused your household's key.", true)]);
    }

    // So the chat can draw the request as the app's and read the answer.
    [Fact]
    public async Task GetHistoryAsync_NamesTheResponseFormat_OnTheRequestThatAskedAndTheAnswer()
    {
        var store = NewStore();
        var asked = new ChatMessage(ChatRole.User, "There is no photo of this meal.");
        asked.SetResponseFormat(new ResponseFormat { Name = "meal_estimate", Schema = System.Text.Json.JsonDocument.Parse("{}").RootElement });
        await store.AppendMessagesAsync(HistoryKey("agent-format", 592),
        [
            new ChatMessage(ChatRole.User, "hola"), new ChatMessage(ChatRole.Assistant, "buenas"),
            asked, new ChatMessage(ChatRole.Assistant, "{\"items\":[]}")
        ]);

        var history = await store.GetHistoryAsync("agent-format", 592, 0);

        history.Select(h => h.ResponseFormat).ShouldBe([null, null, "meal_estimate", "meal_estimate"]);
    }
}