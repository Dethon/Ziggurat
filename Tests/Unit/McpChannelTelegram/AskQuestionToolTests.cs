using System.Text;
using System.Text.Json;
using Domain.DTOs;
using Domain.DTOs.Channel;
using McpChannelTelegram.McpTools;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Shouldly;
using Telegram.Bot.Requests;
using Telegram.Bot.Types;
using Telegram.Bot.Types.ReplyMarkups;

namespace Tests.Unit.McpChannelTelegram;

// The model's question for its turn's person, asked in their chat: a button per choice, and words of
// their own. Each test asks through the tool and answers through the real polling service, so what
// is asserted is what the agent's call gets back and what does, or does not, become a turn.
public class AskQuestionToolTests : IDisposable
{
    private const string PrivateChat = "100:100";
    private const string Thread = "-100200:42";
    private static readonly string _group = $"{TelegramPollingHarness.FamilyGroup}:{TelegramPollingHarness.FamilyGroup}";

    private readonly TelegramPollingHarness _harness = new();
    private readonly IServiceProvider _services;

    public AskQuestionToolTests()
    {
        _harness.BotRegistry.RegisterChat(100, _harness.Bot);
        _harness.BotRegistry.RegisterChat(TelegramPollingHarness.FamilyGroup, _harness.Bot);
        _harness.Accounts.Bind(TelegramPollingHarness.FamilyGroup);

        _services = new ServiceCollection()
            .AddSingleton(_harness.BotRegistry)
            .AddSingleton(_harness.Questions)
            .AddSingleton(_harness.Access)
            .BuildServiceProvider();
    }

    [Fact]
    public async Task ATapOnAChoice_AnswersWithThatChoicesText_AndTheMessageSaysSo()
    {
        var asked = AskAsync("Which colour?", ["Red", "Blue"]);
        var question = await ShownAsync("Which colour?");

        _harness.Enqueue(Tap(question, "Blue", TelegramPollingHarness.AliceId));
        await _harness.RunAsync();

        (await AnswerOfAsync(asked)).ShouldBe("Blue");
        Edit(question).Text.ShouldBe("Which colour?\n\nAnswered: Blue");
        Edit(question).ReplyMarkup.ShouldBeNull();
        (await _harness.ReceiveAsync()).ShouldBeEmpty();
    }

    // A choice is named by its place, never its text: Telegram allows a button's data 64 bytes.
    [Fact]
    public async Task SixLongChoices_EachGetAButtonWhoseDataFitsTelegramsSixtyFourBytes()
    {
        IReadOnlyList<string> choices = [.. Enumerable.Range(1, 6).Select(i => $"{i}: {new string('ñ', 80)}")];

        _ = AskAsync("Which?", choices);
        var question = await ShownAsync("Which?");

        var buttons = Buttons(question);
        buttons.Select(b => b.Text).ShouldBe(choices);
        buttons.ShouldAllBe(b => Encoding.UTF8.GetByteCount(b.CallbackData!) <= 64);
        buttons.Select(b => b.CallbackData).Distinct().Count().ShouldBe(6);
    }

    [Fact]
    public async Task AnOpenQuestion_HasNoKeyboard()
    {
        _ = AskAsync("What name?", []);

        (await ShownAsync("What name?")).ReplyMarkup.ShouldBeNull();
    }

    // Today a message sent while a turn runs is queued behind it; behind a turn that waits on this
    // very answer, it would never be read.
    [Fact]
    public async Task WhatTheAskerTypes_IsTheAnswer_AndStartsNoTurn()
    {
        await _harness.ReceiveAsync();
        var asked = AskAsync("Which colour?", ["Red", "Blue"]);
        var question = await ShownAsync("Which colour?");

        _harness.Enqueue(new Update { Id = 1, Message = TelegramPollingHarness.TextMessage("the green one") });
        await _harness.RunAsync();

        (await AnswerOfAsync(asked)).ShouldBe("the green one");
        Edit(question).Text.ShouldBe("Which colour?\n\nAnswered: the green one");
        (await _harness.ReceiveAsync()).ShouldBeEmpty();
    }

    [Fact]
    public async Task SomebodyElsesTap_LeavesItPending_AndTheyAreToldItIsNotTheirs()
    {
        var asked = AskAsync("Which colour?", ["Red", "Blue"]);
        var question = await ShownAsync("Which colour?");

        _harness.Enqueue(Tap(question, "Red", TelegramPollingHarness.BobId));
        await _harness.RunAsync();

        await Eventually.Settle();
        asked.IsCompleted.ShouldBeFalse();
        _harness.BotClient.Verify(b => b.SendRequest(
            It.Is<AnswerCallbackQueryRequest>(r => r.Text == "This question isn't yours"),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task SomebodyElsesText_LeavesItPending_AndIsAMessageAsEver()
    {
        await _harness.ReceiveAsync();
        var asked = AskAsync("Which colour?", ["Red", "Blue"]);
        await ShownAsync("Which colour?");

        _harness.Enqueue(new Update
        {
            Id = 1,
            Message = TelegramPollingHarness.TextMessage("Red", username: "bob", userId: TelegramPollingHarness.BobId)
        });
        await _harness.RunAsync();

        (await _harness.ReceiveAsync()).ShouldHaveSingleItem().Message!.Content.ShouldBe("Red");
        asked.IsCompleted.ShouldBeFalse();
    }

    // Telegram has not taken the question yet, so what its asker sends meanwhile answers nothing
    // they have seen: it is the message it would have been.
    [Fact]
    public async Task WhatTheAskerTypesBeforeTheQuestionIsShown_IsAMessageAsEver()
    {
        await _harness.ReceiveAsync();
        var sending = new TaskCompletionSource<Message>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = false;
        _harness.BotClient
            .Setup(b => b.SendRequest(It.Is<SendMessageRequest>(r => r.Text == "Which colour?"), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                started = true;
                return sending.Task;
            });
        var asked = AskAsync("Which colour?", []);
        await Eventually.Until(() => started, "the question to be on its way to Telegram");

        _harness.Enqueue(new Update { Id = 1, Message = TelegramPollingHarness.TextMessage("and another thing") });
        await _harness.RunAsync();

        (await _harness.ReceiveAsync()).ShouldHaveSingleItem().Message!.Content.ShouldBe("and another thing");
        asked.IsCompleted.ShouldBeFalse();
    }

    // /cancel must still reach the agent, which stops the very turn that waits.
    [Fact]
    public async Task ACommand_IsNeverAnAnswer()
    {
        await _harness.ReceiveAsync();
        var asked = AskAsync("Which colour?", []);
        await ShownAsync("Which colour?");

        _harness.Enqueue(new Update { Id = 1, Message = TelegramPollingHarness.TextMessage("/cancel") });
        await _harness.RunAsync();

        (await _harness.ReceiveAsync()).ShouldHaveSingleItem().Message!.Content.ShouldBe("/cancel");
        asked.IsCompleted.ShouldBeFalse();
    }

    // A file sent meanwhile is not words to answer with: answering by its caption would lose the file.
    [Fact]
    public async Task AMessageCarryingAFile_IsNotAnAnswer()
    {
        await _harness.ReceiveAsync();
        var asked = AskAsync("Which colour?", []);
        await ShownAsync("Which colour?");
        var photo = TelegramPollingHarness.MediaMessage(caption: "this one");
        photo.Photo = TelegramPollingHarness.Photo();

        _harness.Enqueue(new Update { Id = 1, Message = photo });
        await _harness.RunAsync();

        (await _harness.ReceiveAsync()).ShouldHaveSingleItem().Message!.Attachments.ShouldNotBeNull();
        asked.IsCompleted.ShouldBeFalse();
    }

    // A person's private chat is one chat id on every bot, each numbering its own messages: what they
    // write to another bot, or reply to a message of its, is that bot's and answers nothing here.
    [Fact]
    public async Task WordsWrittenToAnotherBot_AnswerNothing_AndTheAskingBotsStillDo()
    {
        var asking = new Moq.Mock<Telegram.Bot.ITelegramBotClient>();
        asking.Setup(b => b.SendRequest(Moq.It.IsAny<SendMessageRequest>(), Moq.It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Message { Id = 57, Date = DateTime.UtcNow, Chat = new Chat { Id = 1 } });
        var other = Moq.Mock.Of<Telegram.Bot.ITelegramBotClient>();
        var router = new global::McpChannelTelegram.Services.QuestionRouter(new global::McpChannelTelegram.Settings.QuestionSettings(), TimeProvider.System);
        var asked = router.AskAsync(
            new AskQuestionParams { QuestionId = Guid.NewGuid().ToString("N"), ConversationId = PrivateChat, Question = "Which?" },
            (_, _) => Task.FromResult(true), asking.Object, CancellationToken.None);
        var words = TelegramPollingHarness.TextMessage("the weather");
        var reply = TelegramPollingHarness.TextMessage("to the other bot's 57");
        reply.ReplyToMessage = new Message { Id = 57, Date = DateTime.UtcNow, Chat = reply.Chat };
        await Eventually.Until(() => asking.Invocations.Count > 0, "the question to be sent");

        (await router.TryAnswerAsync(other, words, "the weather", CancellationToken.None)).ShouldBe(global::McpChannelTelegram.Services.QuestionTaking.NotAnAnswer);
        (await router.TryAnswerAsync(other, reply, "to the other bot's 57", CancellationToken.None)).ShouldBe(global::McpChannelTelegram.Services.QuestionTaking.NotAnAnswer);
        (await router.IsAnswerByReplyAsync(other, reply, CancellationToken.None)).ShouldBeFalse();
        asked.IsCompleted.ShouldBeFalse();

        (await router.TryAnswerAsync(asking.Object, words, "plum", CancellationToken.None)).Taken.ShouldBeTrue();
        (await asked.WaitAsync(TimeSpan.FromSeconds(5))).Answer.ShouldBe("plum");
    }

    // Whoever wrote could not be checked just now: as a turn the words would queue behind the very turn
    // that waits for them, so they are told to come again and the question keeps waiting.
    [Fact]
    public async Task WordsFromSomebodyWhoCannotBeCheckedJustNow_AreNeitherTheAnswerNorATurn_AndTheyAreToldSo()
    {
        var router = new global::McpChannelTelegram.Services.QuestionRouter(new global::McpChannelTelegram.Settings.QuestionSettings(), TimeProvider.System);
        var bot = new Moq.Mock<Telegram.Bot.ITelegramBotClient>();
        bot.Setup(b => b.SendRequest(Moq.It.IsAny<SendMessageRequest>(), Moq.It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Message { Id = 5, Date = DateTime.UtcNow, Chat = new Chat { Id = 1 } });
        var asked = router.AskAsync(
            new AskQuestionParams { QuestionId = Guid.NewGuid().ToString("N"), ConversationId = PrivateChat, Question = "Which?" },
            (_, _) => throw new HttpRequestException("accounts is away"), bot.Object, CancellationToken.None);
        await Eventually.Until(() => bot.Invocations.Count > 0, "the question to be sent");

        var taking = await router.TryAnswerAsync(bot.Object, TelegramPollingHarness.TextMessage("plum"), "plum", CancellationToken.None);

        taking.Taken.ShouldBeFalse();
        taking.Told.ShouldNotBeNull().ShouldContain("can't check");
        asked.IsCompleted.ShouldBeFalse();
    }

    // Let in only as an answer, and it is none (a file's caption never is): the plain group message it
    // always was, so nothing is said about its file and no turn starts.
    [Fact]
    public async Task InAGroup_TheAskersReplyCarryingAFile_IsLeftAlone()
    {
        await _harness.ReceiveAsync();
        var asked = AskAsync("Which colour?", [], _group);
        var question = await ShownAsync("Which colour?");
        var said = _harness.Sent.Count;
        var photo = ReplyTo(question, TelegramPollingHarness.GroupMessage("this one"));
        photo.Caption = photo.Text;
        photo.Text = null;
        photo.Photo = TelegramPollingHarness.Photo(sizeBytes: 500L * 1024 * 1024);

        _harness.Enqueue(new Update { Id = 1, Message = photo });
        await _harness.RunAsync();

        (await _harness.ReceiveAsync()).ShouldBeEmpty();
        _harness.Sent.Count.ShouldBe(said);
        asked.IsCompleted.ShouldBeFalse();
    }

    [Fact]
    public async Task OfTwoQuestionsWaiting_TypedTextAnswersTheOldest()
    {
        var first = AskAsync("First?", []);
        await ShownAsync("First?");
        var second = AskAsync("Second?", []);
        await ShownAsync("Second?");

        _harness.Enqueue(new Update { Id = 1, Message = TelegramPollingHarness.TextMessage("one") });
        await _harness.RunAsync();

        (await AnswerOfAsync(first)).ShouldBe("one");
        second.IsCompleted.ShouldBeFalse();
    }

    [Fact]
    public async Task OfTwoQuestionsWaiting_AReplyToOneAnswersThatOne()
    {
        var first = AskAsync("First?", []);
        await ShownAsync("First?");
        var second = AskAsync("Second?", []);
        var shown = await ShownAsync("Second?");

        _harness.Enqueue(new Update { Id = 1, Message = ReplyTo(shown, TelegramPollingHarness.TextMessage("two")) });
        await _harness.RunAsync();

        (await AnswerOfAsync(second)).ShouldBe("two");
        first.IsCompleted.ShouldBeFalse();
    }

    [Fact]
    public async Task NobodyAnsweringInTime_AnswersNobody_AndTheMessageSaysSo()
    {
        var asked = AskAsync("Which colour?", ["Red"]);
        var question = await ShownAsync("Which colour?");

        await _harness.QuestionClock.AdvancePastAsync(_harness.Settings.Questions.Timeout);

        (await AnswerOfAsync(asked)).ShouldBeNull();
        Edit(question).Text.ShouldBe("Which colour?\n\nNot answered in time");
        Edit(question).ReplyMarkup.ShouldBeNull();
    }

    // An approval gives up after two minutes; a question is for somebody who walked away from a long task.
    [Fact]
    public void AQuestion_WaitsHalfAnHourUnlessConfigured() =>
        _harness.Settings.Questions.Timeout.ShouldBe(TimeSpan.FromMinutes(30));

    [Fact]
    public async Task TheTurnStopped_AnswersNobody_AndTheMessageAsksNoMore()
    {
        using var turn = new CancellationTokenSource();
        var asked = AskAsync("Which colour?", ["Red"], cancellationToken: turn.Token);
        var question = await ShownAsync("Which colour?");

        await turn.CancelAsync();

        (await AnswerOfAsync(asked)).ShouldBeNull();
        Edit(question).Text.ShouldBe("Which colour?\n\nNo longer asked");
    }

    [Fact]
    public async Task AnEditTelegramRefuses_NeverFailsTheCall()
    {
        _harness.BotClient
            .Setup(b => b.SendRequest(It.IsAny<EditMessageTextRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("message to edit not found"));
        var asked = AskAsync("Which colour?", ["Red"]);
        var question = await ShownAsync("Which colour?");

        _harness.Enqueue(Tap(question, "Red", TelegramPollingHarness.AliceId));
        await _harness.RunAsync();

        (await AnswerOfAsync(asked)).ShouldBe("Red");
    }

    // Once answered it is over: a later tap answers nothing, and the next message is a turn again.
    [Fact]
    public async Task OnceAnswered_TheNextMessageIsATurnAgain()
    {
        await _harness.ReceiveAsync();
        var asked = AskAsync("Which colour?", ["Red"]);
        var question = await ShownAsync("Which colour?");

        _harness.Enqueue(
            new Update { Id = 1, Message = TelegramPollingHarness.TextMessage("green") },
            Tap(question, "Red", TelegramPollingHarness.AliceId, updateId: 2),
            new Update { Id = 3, Message = TelegramPollingHarness.TextMessage("and now do it") });
        await _harness.RunAsync();

        (await AnswerOfAsync(asked)).ShouldBe("green");
        (await _harness.ReceiveAsync()).ShouldHaveSingleItem().Message!.Content.ShouldBe("and now do it");
        _harness.BotClient.Verify(b => b.SendRequest(
            It.Is<AnswerCallbackQueryRequest>(r => r.Text == "This question is no longer asked"),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    // Who may answer is the call token's person: a call signed for nobody is nobody's to answer,
    // whichever sender its context names.
    [Fact]
    public async Task AQuestionOnACallSignedForNobody_IsNobodysToAnswer()
    {
        await _harness.ReceiveAsync();
        var asked = AskAsync("Which colour?", ["Red"], turn: PersonsTurn("alice", PrivateChat) with { Principal = null });
        var question = await ShownAsync("Which colour?");

        _harness.Enqueue(
            Tap(question, "Red", TelegramPollingHarness.AliceId),
            new Update { Id = 2, Message = TelegramPollingHarness.TextMessage("Red") });
        await _harness.RunAsync();

        (await _harness.ReceiveAsync()).ShouldHaveSingleItem().Message!.Content.ShouldBe("Red");
        asked.IsCompleted.ShouldBeFalse();
    }

    // In a group a plain message addresses nobody, the bot included, so it is not taken for the answer.
    [Fact]
    public async Task InAGroup_TheAskersPlainMessage_IsNotTheAnswer()
    {
        await _harness.ReceiveAsync();
        var asked = AskAsync("Which colour?", [], _group);
        await ShownAsync("Which colour?");

        _harness.Enqueue(new Update { Id = 1, Message = TelegramPollingHarness.GroupMessage("anyone seen my keys?") });
        await _harness.RunAsync();

        (await _harness.ReceiveAsync()).ShouldBeEmpty();
        asked.IsCompleted.ShouldBeFalse();
    }

    [Fact]
    public async Task InAGroup_TheAskersReplyToTheQuestion_IsTheAnswer_AndStartsNoTurn()
    {
        await _harness.ReceiveAsync();
        var asked = AskAsync("Which colour?", [], _group);
        var question = await ShownAsync("Which colour?");

        _harness.Enqueue(new Update { Id = 1, Message = ReplyTo(question, TelegramPollingHarness.GroupMessage("green")) });
        await _harness.RunAsync();

        (await AnswerOfAsync(asked)).ShouldBe("green");
        (await _harness.ReceiveAsync()).ShouldBeEmpty();
    }

    // Nobody else's reply to it is said to the bot either: as any plain message in a group, it is
    // neither a turn nor answered, whoever sent it.
    [Theory]
    [InlineData(TelegramPollingHarness.BobId)]
    [InlineData(99)]
    public async Task InAGroup_SomebodyElsesReplyToTheQuestion_IsLeftAlone(long sender)
    {
        await _harness.ReceiveAsync();
        var asked = AskAsync("Which colour?", [], _group);
        var question = await ShownAsync("Which colour?");

        _harness.Enqueue(new Update
        {
            Id = 1,
            Message = ReplyTo(question, TelegramPollingHarness.GroupMessage("green", username: "other", userId: sender))
        });
        await _harness.RunAsync();

        (await _harness.ReceiveAsync()).ShouldBeEmpty();
        _harness.Sent.ShouldHaveSingleItem().ShouldBe(question);
        asked.IsCompleted.ShouldBeFalse();
    }

    // A forum thread is the bot's own, like a private chat: whatever its asker writes there answers.
    [Fact]
    public async Task InAForumThread_WhatTheAskerTypes_IsTheAnswer()
    {
        await _harness.ReceiveAsync();
        var asked = AskAsync("Which colour?", [], Thread);
        var question = await ShownAsync("Which colour?");
        var typed = TelegramPollingHarness.GroupMessage("green");
        typed.MessageThreadId = 42;

        _harness.Enqueue(new Update { Id = 1, Message = typed });
        await _harness.RunAsync();

        question.MessageThreadId.ShouldBe(42);
        (await AnswerOfAsync(asked)).ShouldBe("green");
        (await _harness.ReceiveAsync()).ShouldBeEmpty();
    }

    // A question waits in its own conversation: the same person's words in another start a turn there.
    [Fact]
    public async Task WhatTheAskerTypesInAnotherConversation_IsATurnThere()
    {
        await _harness.ReceiveAsync();
        var asked = AskAsync("Which colour?", [], Thread);
        await ShownAsync("Which colour?");

        _harness.Enqueue(new Update { Id = 1, Message = TelegramPollingHarness.TextMessage("hello") });
        await _harness.RunAsync();

        (await _harness.ReceiveAsync()).ShouldHaveSingleItem().Message!.ConversationId.ShouldBe(PrivateChat);
        asked.IsCompleted.ShouldBeFalse();
    }

    [Fact]
    public async Task ADictatedVoiceNoteFromTheAsker_IsTheAnswer()
    {
        await _harness.ReceiveAsync();
        _harness.Transcriber.Result = new() { Text = "el verde" };
        _harness.GivenTelegramHolds("voice-1", TelegramPollingHarness.OggOpusFixture, "voice/file_1.oga");
        var asked = AskAsync("Which colour?", []);
        await ShownAsync("Which colour?");
        var spoken = TelegramPollingHarness.MediaMessage();
        spoken.Voice = TelegramPollingHarness.VoiceNote();

        _harness.Enqueue(new Update { Id = 1, Message = spoken });
        await _harness.RunAsync();

        (await AnswerOfAsync(asked)).ShouldBe("el verde");
        (await _harness.ReceiveAsync()).ShouldBeEmpty();
    }

    // A chat no bot has heard from since this server started has nobody to show the question to.
    [Fact]
    public async Task AChatNoBotWritesThrough_AnswersNobody()
    {
        var asked = AskAsync("Which colour?", [], "555:555");

        (await AnswerOfAsync(asked)).ShouldBeNull();
        _harness.Sent.ShouldBeEmpty();
    }

    private Task<string> AskAsync(
        string question, IReadOnlyList<string> choices, string conversation = PrivateChat,
        ConversationContext? turn = null, CancellationToken cancellationToken = default) =>
        AskQuestionTool.RunAsync(
            Guid.NewGuid().ToString("N"), conversation, question, choices, turn ?? PersonsTurn("alice", conversation),
            _services, cancellationToken);

    private static async Task<string?> AnswerOfAsync(Task<string> asked) =>
        JsonSerializer.Deserialize<QuestionAnswer>(
            await asked.WaitAsync(TimeSpan.FromSeconds(5)), ChannelProtocol.SerializerOptions)!.Answer;

    // The question's message, once it is out: the call that sent it is still waiting on the answer.
    private async Task<SendMessageRequest> ShownAsync(string question)
    {
        await Eventually.Until(() => _harness.Sent.Any(m => m.Text == question), $"'{question}' to be asked");
        return _harness.Sent.Single(m => m.Text == question);
    }

    private static IReadOnlyList<InlineKeyboardButton> Buttons(SendMessageRequest question) =>
        [.. question.ReplyMarkup.ShouldBeOfType<InlineKeyboardMarkup>().InlineKeyboard.SelectMany(row => row)];

    private Update Tap(SendMessageRequest question, string choice, long from, int updateId = 1) => new()
    {
        Id = updateId,
        CallbackQuery = new CallbackQuery
        {
            Id = $"cb-{updateId}",
            Data = Buttons(question).Single(b => b.Text == choice).CallbackData,
            From = new User { Id = from, IsBot = false, FirstName = "Someone" }
        }
    };

    private Message ReplyTo(SendMessageRequest question, Message reply)
    {
        reply.ReplyToMessage = new Message { Id = _harness.IdOf(question), Date = DateTime.UtcNow, Chat = reply.Chat };
        return reply;
    }

    private EditMessageTextRequest Edit(SendMessageRequest question) =>
        _harness.BotClient.Invocations
            .Select(invocation => invocation.Arguments[0])
            .OfType<EditMessageTextRequest>()
            .Single(edit => edit.MessageId == _harness.IdOf(question));

    // The context a person's own message reaches this server with: the principal is the call token's.
    private static ConversationContext PersonsTurn(string name, string conversation)
    {
        var account = FakeTelegramAccounts.AccountOf(name).Account;
        return new ConversationContext(
            TelegramPollingHarness.AgentId, conversation, name, new ReplyTarget("telegram", conversation),
            Principal: new Principal("telegram", account.UserId, account));
    }

    public void Dispose() => _harness.Dispose();
}