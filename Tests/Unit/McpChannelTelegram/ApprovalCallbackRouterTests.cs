using System.Text;
using System.Text.RegularExpressions;
using Domain.DTOs;
using Domain.DTOs.Channel;
using McpChannelTelegram.Services;
using Moq;
using Shouldly;
using Telegram.Bot;
using Telegram.Bot.Types;

namespace Tests.Unit.McpChannelTelegram;

public class ApprovalCallbackRouterTests
{
    private readonly ApprovalCallbackRouter _sut = new();
    private readonly Mock<ITelegramBotClient> _botClient = new();

    // The person whose message started the turn the approval belongs to.
    private static readonly IReadOnlySet<long> _asker = new HashSet<long> { 1 };

    [Theory]
    [InlineData("tool_approve", "approved")]
    [InlineData("tool_always", "approved_and_remember")]
    [InlineData("tool_waive", "approved_for_conversation")]
    [InlineData("tool_reject", "denied")]
    public async Task RegisterApproval_ThenCallback_ReturnsExpectedResult(string callbackPrefix, string expectedResult)
    {
        var (approvalId, resultTask) = _sut.RegisterApproval(TimeSpan.FromSeconds(10), _asker, CancellationToken.None);

        var query = CreateCallbackQuery($"{callbackPrefix}:{approvalId}");
        await _sut.HandleCallbackQueryAsync(_botClient.Object, query, CancellationToken.None);

        var result = await resultTask;
        result.ShouldBe(expectedResult);
    }

    // A question nobody answered in its two minutes is turned down, and every copy says so and offers
    // its buttons no more: in pass 20 the operator's timed-out web_browse kept a live-looking
    // keyboard in their private chat, nothing else was said there, and a later tap answered only
    // "This approval request has expired."
    [Fact]
    public async Task RegisterApproval_Timeout_EditsEveryCopyToSayItWasNotAnsweredInTime()
    {
        var (approvalId, resultTask) = _sut.RegisterApproval(TimeSpan.FromMilliseconds(50), _asker, CancellationToken.None);
        _sut.Shown(approvalId, _botClient.Object, 100, 7);
        _sut.Shown(approvalId, _botClient.Object, -200, 9);

        (await resultTask).ShouldBe("denied");

        foreach (var (chat, message) in new[] { (100L, 7), (-200L, 9) })
        {
            _botClient.Verify(b => b.SendRequest(
                It.Is<Telegram.Bot.Requests.EditMessageTextRequest>(r =>
                    r.ChatId.Identifier == chat && r.MessageId == message && r.Text!.Contains("Not answered in time")),
                It.IsAny<CancellationToken>()), Times.Once);
        }
    }

    // The turn that asked was called off (stopped, or the agent went away): the copies stop asking too.
    [Fact]
    public async Task RegisterApproval_Cancelled_EditsEveryCopyToSayItIsNoLongerAsked()
    {
        using var cts = new CancellationTokenSource();
        var (approvalId, resultTask) = _sut.RegisterApproval(TimeSpan.FromSeconds(30), _asker, cts.Token);
        _sut.Shown(approvalId, _botClient.Object, 100, 7);

        await cts.CancelAsync();

        (await resultTask).ShouldBe("denied");
        _botClient.Verify(b => b.SendRequest(
            It.Is<Telegram.Bot.Requests.EditMessageTextRequest>(r => r.MessageId == 7 && r.Text!.Contains("no longer asked")),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    // Whoever may answer is asked of the accounts service, and the question can run out meanwhile. It was turned
    // down then: a tap told "Approved" is told of something that never ran.
    [Fact]
    public async Task HandleCallbackQueryAsync_ApprovalThatRanOutDuringTheTap_AnswersExpired()
    {
        using var cts = new CancellationTokenSource();
        var asked = new TaskCompletionSource();
        var answered = new TaskCompletionSource<bool>();
        var (approvalId, resultTask) = _sut.RegisterApproval(
            TimeSpan.FromSeconds(30),
            (_, _) =>
            {
                asked.SetResult();
                return answered.Task;
            },
            cts.Token);
        _sut.Shown(approvalId, _botClient.Object, 100, 7);

        var tap = _sut.HandleCallbackQueryAsync(_botClient.Object, CreateCallbackQuery($"tool_approve:{approvalId}"), CancellationToken.None);
        await asked.Task;
        await cts.CancelAsync();
        (await resultTask).ShouldBe("denied");
        answered.SetResult(true);

        (await tap).ShouldBeTrue();
        _botClient.Verify(b => b.SendRequest(
            It.Is<Telegram.Bot.Requests.AnswerCallbackQueryRequest>(r => r.Text!.Contains("expired")),
            It.IsAny<CancellationToken>()), Times.Once);
        _botClient.Verify(b => b.SendRequest(
            It.Is<Telegram.Bot.Requests.EditMessageTextRequest>(r => r.Text!.Contains("Approved")),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData("tool_approve", "This approval request has expired.")]
    [InlineData("alert_dismiss", "This alert is over.")]
    public async Task HandleCallbackQueryAsync_OnACardThatIsOver_SaysWhatIsOver(string button, string said)
    {
        var query = CreateCallbackQuery($"{button}:nonexistent");

        var handled = await _sut.HandleCallbackQueryAsync(_botClient.Object, query, CancellationToken.None);

        handled.ShouldBeTrue();
        _botClient.Verify(b => b.SendRequest(
            It.Is<Telegram.Bot.Requests.AnswerCallbackQueryRequest>(r =>
                r.Text == said),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task HandleCallbackQueryAsync_Approve_EditsMessage()
    {
        var (approvalId, _) = _sut.RegisterApproval(TimeSpan.FromSeconds(10), _asker, CancellationToken.None);

        var query = CreateCallbackQuery($"tool_approve:{approvalId}", withMessage: true);
        await _sut.HandleCallbackQueryAsync(_botClient.Object, query, CancellationToken.None);

        _botClient.Verify(b => b.SendRequest(
            It.IsAny<Telegram.Bot.Requests.EditMessageTextRequest>(),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    // Telegram takes no answer to a tap that waited too long, though the tap counted: the buttons left on screen
    // would say it is still asked, and the next tap is told it expired.
    [Theory]
    [InlineData("tool_approve", "approved", "Approved")]
    [InlineData("alert_dismiss", "dismissed", "Rice & peas \u2014 dismissed")]
    public async Task HandleCallbackQueryAsync_ATapTelegramTakesNoAnswerTo_StillSettlesAndEditsEveryCopy(
        string button, string result, string said)
    {
        var (id, resultTask) = button == "alert_dismiss"
            ? _sut.RegisterAlert((_, _) => Task.FromResult(true), Guid.NewGuid().ToString("N"), "Rice & peas", CancellationToken.None)
            : _sut.RegisterApproval(TimeSpan.FromSeconds(30), _asker, CancellationToken.None);
        _sut.Shown(id, _botClient.Object, -200, 9);
        _botClient
            .Setup(b => b.SendRequest(It.IsAny<Telegram.Bot.Requests.AnswerCallbackQueryRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new Telegram.Bot.Exceptions.ApiRequestException("Bad Request: query is too old", 400));

        await Should.ThrowAsync<Telegram.Bot.Exceptions.ApiRequestException>(() => _sut.HandleCallbackQueryAsync(
            _botClient.Object, CreateCallbackQuery($"{button}:{id}", withMessage: true), CancellationToken.None));

        (await resultTask).ShouldBe(result);
        foreach (var (chat, message) in new[] { (100L, 42), (-200L, 9) })
        {
            _botClient.Verify(b => b.SendRequest(
                It.Is<Telegram.Bot.Requests.EditMessageTextRequest>(r =>
                    r.ChatId.Identifier == chat && r.MessageId == message && r.Text!.Contains(said)),
                It.IsAny<CancellationToken>()), Times.Once);
        }
    }

    // An approval id is a whole GUID, so one cannot be guessed, and every button still fits the
    // 64 bytes Telegram allows a callback's data.
    [Fact]
    public void CreateApprovalKeyboard_EveryButton_CarriesAFullGuidWithinTheCallbackLimit()
    {
        var (approvalId, _) = _sut.RegisterApproval(TimeSpan.FromSeconds(10), _asker, CancellationToken.None);

        var buttons = ApprovalCallbackRouter
            .CreateApprovalKeyboard(approvalId, new Account("home", "fran"), [], askedHere: true)
            .InlineKeyboard.SelectMany(row => row).ToList();

        buttons.Count.ShouldBe(4);
        buttons.ShouldAllBe(b => Regex.IsMatch(b.CallbackData!, "^tool_[a-z]+:[0-9a-f]{32}$"));
        buttons.ShouldAllBe(b => Encoding.UTF8.GetByteCount(b.CallbackData!) <= 64);
    }

    // A waiver is somebody's, and never answers a call as them on a site: without either the keyboard offers none.
    [Theory]
    [InlineData(true, null, true)]
    [InlineData(true, ExecScreenCodes.Destructive, true)]
    [InlineData(true, ExecScreenCodes.AsPerson, false)]
    [InlineData(true, ExecScreenCodes.EachTime, false)]
    [InlineData(false, null, false)]
    public void CreateApprovalKeyboard_OffersToWaive_OnlyWhatAWaiverAnswers(bool hasAsker, string? screen, bool offers)
    {
        var request = new ToolApprovalRequest(null, "mcp__shop__buy", new Dictionary<string, object?>())
        {
            Screen = screen is null ? null : [screen]
        };

        ApprovalCallbackRouter
            .CreateApprovalKeyboard(Guid.NewGuid().ToString("N"), hasAsker ? new Account("home", "fran") : null, [request], askedHere: true)
            .InlineKeyboard.SelectMany(row => row).Any(b => b.CallbackData!.StartsWith("tool_waive:"))
            .ShouldBe(offers);
    }

    // Asked about each time, it is answered for this once: a yes or a no.
    [Fact]
    public void CreateApprovalKeyboard_ForACallAskedAboutEachTime_OffersYesAndNoAlone()
    {
        var request = new ToolApprovalRequest(null, "mcp__post__send", new Dictionary<string, object?>())
        {
            Screen = [ExecScreenCodes.EachTime]
        };

        ApprovalCallbackRouter.CreateApprovalKeyboard("abc", new Account("home", "fran"), [request], askedHere: true)
            .InlineKeyboard.SelectMany(row => row).Select(b => b.CallbackData)
            .ShouldBe(["tool_approve:abc", "tool_reject:abc"]);
    }

    [Fact]
    public async Task HandleCallbackQueryAsync_SomebodyElsesTap_AnswersNotYoursAndStaysPending()
    {
        var (approvalId, resultTask) = _sut.RegisterApproval(TimeSpan.FromSeconds(10), _asker, CancellationToken.None);

        var query = CreateCallbackQuery($"tool_approve:{approvalId}", withMessage: true, fromUserId: 2);
        var handled = await _sut.HandleCallbackQueryAsync(_botClient.Object, query, CancellationToken.None);

        handled.ShouldBeTrue();
        resultTask.IsCompleted.ShouldBeFalse();
        _botClient.Verify(b => b.SendRequest(
            It.Is<Telegram.Bot.Requests.AnswerCallbackQueryRequest>(r => r.Text == "This approval isn't yours"),
            It.IsAny<CancellationToken>()), Times.Once);
        _botClient.Verify(b => b.SendRequest(
            It.IsAny<Telegram.Bot.Requests.EditMessageTextRequest>(),
            It.IsAny<CancellationToken>()), Times.Never);

        // The asker can still answer it afterwards.
        await _sut.HandleCallbackQueryAsync(
            _botClient.Object, CreateCallbackQuery($"tool_reject:{approvalId}"), CancellationToken.None);
        (await resultTask).ShouldBe("denied");
    }

    private static CallbackQuery CreateCallbackQuery(string? data, bool withMessage = false, long fromUserId = 1)
    {
        var query = new CallbackQuery
        {
            Id = "cb-1",
            Data = data,
            From = new User { Id = fromUserId, IsBot = false, FirstName = "Test" }
        };

        if (withMessage)
        {
            query.Message = new Message
            {
                Id = 42,
                Date = DateTime.UtcNow,
                Chat = new Chat { Id = 100, Type = Telegram.Bot.Types.Enums.ChatType.Private }
            };
        }

        return query;
    }
}