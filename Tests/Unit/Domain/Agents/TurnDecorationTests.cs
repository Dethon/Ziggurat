using System.Text.Json;
using Domain.Agents;
using Domain.Conversations;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.Extensions;
using Domain.Prompts;
using Microsoft.Extensions.AI;
using Shouldly;

namespace Tests.Unit.Domain.Agents;

public class TurnDecorationTests
{
    private static string FirstText(ChatMessage message, TimeZoneInfo? localTimeZone = null) =>
        TurnDecoration.Apply(message, localTimeZone ?? TimeZoneInfo.Utc)
            .Contents.OfType<TextContent>().First().Text;

    [Fact]
    public void Apply_WithSenderAndLocation_PrefixesRoom()
    {
        var msg = new ChatMessage(ChatRole.User, "lights on");
        msg.SetSenderId("household");
        msg.SetLocation("the office");

        FirstText(msg).ShouldStartWith("Message from household (in the office):");
    }

    [Fact]
    public void Apply_WithSenderLocationAndSatellite_RendersViaSatellite()
    {
        var msg = new ChatMessage(ChatRole.User, "lights on");
        msg.SetSenderId("household");
        msg.SetLocation("the office");
        msg.SetSatelliteId("kitchen-01");

        FirstText(msg).ShouldStartWith("Message from household (in the office via kitchen-01):");
    }

    [Fact]
    public void Apply_WithSenderAndSatelliteNoLocation_RendersViaSatellite()
    {
        var msg = new ChatMessage(ChatRole.User, "lights on");
        msg.SetSenderId("household");
        msg.SetSatelliteId("kitchen-01");

        FirstText(msg).ShouldStartWith("Message from household (via kitchen-01):");
    }

    // Said with every message rather than once at the start: a side chat summarised since would have forgotten it is one.
    [Fact]
    public void Apply_InASideChat_SaysSoFirst_WithTheMainChatsNews()
    {
        var msg = new ChatMessage(ChatRole.User, "is that normal?");
        msg.SetSenderId("fran");
        msg.SetSideChat(_note);

        var text = string.Concat(TurnDecoration.Apply(msg, TimeZoneInfo.Utc).Contents.OfType<TextContent>().Select(c => c.Text));

        text.ShouldBe($"{SideChatPrompt.Note(msg.GetSideChat()!)}\nMessage from fran:\nis that normal?");
        text.ShouldContain("assistant: Three failed.");
    }

    // A reply between steps has nothing unfinished to tell, and is still being written.
    [Fact]
    public void ASideChatsNote_SaysOnlyWhatIsSoOfTheMainChat()
    {
        var plain = SideChatPrompt.Note(new SideChatNote(ReadsMain: true));

        SideChatPrompt.Note(new SideChatNote(ReadsMain: false)).ShouldBe(plain);
        SideChatPrompt.Note(new SideChatNote(ReadsMain: true, Replying: true))
            .ShouldStartWith($"{plain}\n\n[The main chat's reply is still being written.");
        SideChatPrompt.Note(new SideChatNote(ReadsMain: true, Rewritten: true))
            .ShouldStartWith($"{plain}\n\n[The main chat was rewritten");
    }

    [Fact]
    public void TheHeadingOverTheMainChatsNews_IsTheHostsWordsAlone()
    {
        var heading = new ChatMessage(ChatRole.User, []);
        heading.MarkMainChatsNews();

        TurnDecoration.Apply(heading, TimeZoneInfo.Utc).Text.ShouldBe(SideChatPrompt.News);
        heading.Contents.ShouldBeEmpty();
        var read = JsonSerializer.Deserialize<ChatMessage>(JsonSerializer.Serialize(heading, ConversationJson.Options), ConversationJson.Options)!;
        FirstText(read).ShouldBe(SideChatPrompt.News);
    }

    private static readonly SideChatNote _note = new(ReadsMain: true, Replying: true, UnderWay: "assistant: Three failed.");

    // Kept with the message as every host's note on it is, and read back from the store the same.
    [Fact]
    public void SideChat_ReadBackFromTheStore_IsTheSame()
    {
        var msg = new ChatMessage(ChatRole.User, "is that normal?");
        msg.SetSideChat(_note);

        var read = JsonSerializer.Deserialize<ChatMessage>(JsonSerializer.Serialize(msg, ConversationJson.Options), ConversationJson.Options)!;

        read.GetSideChat().ShouldBe(msg.GetSideChat());
        FirstText(read).ShouldBe(FirstText(msg));
    }

    [Theory]
    [InlineData("   ")]
    public void Apply_WithSenderAndBlankOrNoLocation_OmitsRoom(string? location)
    {
        var msg = new ChatMessage(ChatRole.User, "lights on");
        msg.SetSenderId("household");
        if (location is not null)
        {
            msg.AdditionalProperties!["Location"] = location;
        }

        FirstText(msg).ShouldStartWith("Message from household:");
        FirstText(msg).ShouldNotContain("(in");
    }

    [Fact]
    public void Apply_WithLocationButNoSender_IgnoresLocation()
    {
        var msg = new ChatMessage(ChatRole.User, "lights on");
        msg.SetLocation("the office");
        msg.SetTimestamp(new DateTimeOffset(2026, 6, 4, 18, 22, 1, TimeSpan.Zero));

        FirstText(msg).ShouldStartWith("[Current time: ");
        FirstText(msg).ShouldNotContain("Message from");
        FirstText(msg).ShouldNotContain("(in");
    }

    [Fact]
    public void Apply_WithTimestampOnly_RendersTimeWithoutSender()
    {
        var msg = new ChatMessage(ChatRole.User, "lights on");
        msg.SetTimestamp(new DateTimeOffset(2026, 6, 4, 18, 22, 1, TimeSpan.Zero));

        FirstText(msg).ShouldStartWith("[Current time: ");
        FirstText(msg).ShouldContain("]:\n");
        FirstText(msg).ShouldNotContain("Message from");
    }

    [Fact]
    public void Apply_RendersTimestampInLocalZone()
    {
        var zone = TimeZoneInfo.CreateCustomTimeZone("test-plus2", TimeSpan.FromHours(2), "p2", "p2");
        var msg = new ChatMessage(ChatRole.User, "hi");
        msg.SetSenderId("u");
        msg.SetTimestamp(new DateTimeOffset(2026, 6, 4, 18, 22, 1, TimeSpan.Zero)); // 18:22:01 UTC

        FirstText(msg, zone).ShouldStartWith("[Current time: 2026-06-04 20:22:01 +02:00]");
    }

    [Fact]
    public void Apply_WithDismissedAlert_PrefixesDismissalContext()
    {
        var msg = new ChatMessage(ChatRole.User, "five more minutes");
        msg.SetSenderId("household");
        msg.SetDismissedAlert("alarm \"Take out the trash\"");

        FirstText(msg).ShouldStartWith(
            "[The user just dismissed the alarm \"Take out the trash\"]\nMessage from household:");
    }

    [Fact]
    public void Apply_WithOfflineServers_NamesThemOnOneLineBeforeTheSender()
    {
        var msg = new ChatMessage(ChatRole.User, "print my list");
        msg.SetSenderId("household");
        msg.SetOfflineServers(["printer", "vault"]);

        FirstText(msg).ShouldStartWith(
            "[Offline household servers: printer, vault. Their tools are missing this turn; tell the user if the "
            + "request needs them]\nMessage from household:");
    }

    // A message read back from the store carries the names as JSON, and a later turn's request
    // decorates it exactly as its own turn did, so the cached history is the same bytes every time.
    [Fact]
    public void Apply_WithOfflineServersReadBackFromTheStore_NamesThemTheSame()
    {
        var msg = new ChatMessage(ChatRole.User, "print my list");
        msg.SetOfflineServers(["printer"]);
        var stored = System.Text.Json.JsonSerializer.Deserialize<ChatMessage>(
            System.Text.Json.JsonSerializer.Serialize(msg))!;

        FirstText(stored).ShouldBe(FirstText(msg));
    }

    [Fact]
    public void Apply_WithNoOfflineServers_SaysNothingAboutThem()
    {
        var msg = new ChatMessage(ChatRole.User, "print my list");
        msg.SetOfflineServers(["printer"]);
        msg.SetOfflineServers([]);

        TurnDecoration.Apply(msg, TimeZoneInfo.Utc).Text.ShouldBe("print my list");
    }

    [Fact]
    public void Apply_WithMemoryContextAndSenderPrefix_PutsTheRecallBlockFirst()
    {
        var msg = new ChatMessage(ChatRole.User, "lights on");
        msg.SetSenderId("household");
        msg.SetMemoryContext(new MemoryContext([], new PersonalityProfile
        {
            UserId = "household",
            Summary = "Brief communicator",
            LastUpdated = new DateTimeOffset(2026, 1, 3, 0, 0, 0, TimeSpan.Zero)
        }));

        var texts = TurnDecoration.Apply(msg, TimeZoneInfo.Utc)
            .Contents.OfType<TextContent>().Select(c => c.Text).ToList();

        texts[0].ShouldStartWith("[Memory context]");
        texts[1].ShouldStartWith("Message from household:");
        texts[2].ShouldBe("lights on");
    }

    [Fact]
    public void Apply_ToAnAssistantMessage_DecoratesNothing()
    {
        var msg = new ChatMessage(ChatRole.Assistant, "the lights are on");
        msg.SetSenderId("household");
        msg.SetTimestamp(new DateTimeOffset(2026, 6, 4, 18, 22, 1, TimeSpan.Zero));
        msg.SetMemoryContext(new MemoryContext([], null));

        FirstText(msg).ShouldBe("the lights are on");
    }
}