using System.Collections.Concurrent;
using Domain.Conversations;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.WebChat;
using Domain.Extensions;
using McpChannelSignalR.Internal;

namespace McpChannelSignalR.Services;

public sealed partial class ApprovalService
{
    private readonly ConcurrentDictionary<string, QuestionContext> _pendingQuestions = new();
    private long _questionsAsked;

    // Unlike an approval, a question nobody can see yet waits (user's decision, 2026-12-14): the person
    // walked away from a long task, and the push brings them back to a page that then draws it. It
    // ends on an answer, with its turn (the call's token), on Stop and with its topic.
    public async Task<QuestionAnswer> AskQuestionAsync(
        AskQuestionParams p, Account? asker = null, CancellationToken ct = default, string? agentId = null)
    {
        var questionId = OwnIdOf(p.QuestionId);
        var context = new QuestionContext
        {
            ConversationId = p.ConversationId,
            Asked = new QuestionAskedMessage(questionId, p.Question, p.Choices, asker?.UserId),
            Asker = asker,
            AgentId = agentId,
            Order = Interlocked.Increment(ref _questionsAsked)
        };

        if (!_pendingQuestions.TryAdd(questionId, context))
        {
            // Already asked under this id: one card is enough, and it answers the first call.
            return new QuestionAnswer();
        }

        try
        {
            // Kept before it is written, so a page joining between the two finds it either way.
            if (TopicOf(context) is { } topicId)
            {
                streamService.WriteQuestion(topicId, context.Asked);
            }
            else
            {
                await FindHeldTopicAsync(context, ct);
            }

            _ = TellViewersAsync(context, "OnQuestionAsked",
                (id, spaceSlug) => new QuestionWaitingNotification(id, context.Asked, spaceSlug));
            if (asker is not null)
            {
                _ = PushQuestionAsync(asker, context);
            }

            return new QuestionAnswer { Answer = await context.WaitForAnswerAsync(ct) };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (_pendingQuestions.TryRemove(questionId, out _))
            {
                await NotifyQuestionResolvedAsync(context);
            }

            throw;
        }
        finally
        {
            _pendingQuestions.TryRemove(questionId, out _);
            context.Dispose();
        }
    }

    // False once it is no longer pending: answered already, or over with its turn.
    public async Task<bool> AnswerQuestionAsync(string questionId, string answer)
    {
        if (!_pendingQuestions.TryRemove(questionId, out var context))
        {
            return false;
        }

        await NotifyQuestionResolvedAsync(context);
        return context.TrySetAnswer(answer);
    }

    // Which topic a pending question is asked in, so whoever answers it is held to that topic's
    // visibility. Null once it is answered, and while no page has opened its conversation here.
    public string? TopicOfQuestion(string questionId) =>
        _pendingQuestions.TryGetValue(questionId, out var context) ? TopicOf(context) : null;

    // Whose question it is: the one account that may answer it. Null for a turn acting for nobody.
    public Account? AskerOfQuestion(string questionId) =>
        _pendingQuestions.TryGetValue(questionId, out var context) ? context.Asker : null;

    // Every question a topic still waits on, oldest first: what a page joining it, or back on it, draws.
    public IReadOnlyList<QuestionAskedMessage> PendingQuestionsForTopic(string topicId) =>
        [.. QuestionsOf(topicId).Select(kv => kv.Value.Asked)];

    private async Task EndQuestionsOfTopicAsync(string topicId, bool answered)
    {
        foreach (var (questionId, _) in QuestionsOf(topicId))
        {
            if (!_pendingQuestions.TryRemove(questionId, out var context))
            {
                continue;
            }

            await NotifyQuestionResolvedAsync(context);
            if (answered)
            {
                context.TrySetAnswer(null);
            }
        }
    }

    private List<KeyValuePair<string, QuestionContext>> QuestionsOf(string topicId) =>
        [.. _pendingQuestions.Where(kv => TopicOf(kv.Value) == topicId).OrderBy(kv => kv.Value.Order)];

    // The topic its conversation is open under now, else the one it was last found under: a deleted
    // topic's session is ended before its questions are.
    private string? TopicOf(QuestionContext context) =>
        sessionService.GetTopicIdByConversationId(context.ConversationId) is { } topicId
            ? context.TopicId = topicId
            : context.TopicId;

    private Task NotifyQuestionResolvedAsync(QuestionContext context) =>
        TellViewersAsync(context, "OnQuestionResolved",
            (topicId, spaceSlug) => new QuestionResolvedNotification(topicId, context.Asked.QuestionId, spaceSlug));

    // With no session here (this server started again under a running turn, a fire nobody watches) the
    // store still holds the conversation's topic under the agent that asked: found once, it is where
    // the push opens and whose row is marked. One no topic holds stays nobody's until a page brings one.
    private async Task FindHeldTopicAsync(QuestionContext context, CancellationToken ct)
    {
        if (context.AgentId is not { } agentId || ConversationIdentity.Parse(context.ConversationId) is not { } conversation)
        {
            return;
        }

        try
        {
            context.Held = await threadStore.GetTopicByChatIdAndThreadIdAsync(agentId, conversation.ChatId, conversation.ThreadId, ct);
            context.TopicId ??= context.Held?.TopicId;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "The topic of question {QuestionId} could not be read", context.Asked.QuestionId);
        }
    }

    // To whoever may see the question's topic and nobody else: through its session where one is open,
    // else by the topic as the store held it. A question no topic holds yet is told to nobody.
    private async Task TellViewersAsync(QuestionContext context, string method, Func<string, string?, object> notificationFor)
    {
        if (TopicOf(context) is not { } topicId)
        {
            return;
        }

        if (sessionService.TryGetSession(topicId, out _) || context.Held is not { } held)
        {
            await TellTopicAsync(topicId, method, spaceSlug => notificationFor(topicId, spaceSlug));
            return;
        }

        try
        {
            await hubNotificationSender.SendToTopicAsync(held, held.SpaceSlug, method, notificationFor(topicId, held.SpaceSlug));
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to tell topic {TopicId} of {Method}", topicId, method);
        }
    }

    // Every question still waiting in a topic, with what says who may see it: the session's topic
    // where one is open, read by the hub, else the topic as the store held it.
    public IReadOnlyList<(string TopicId, TopicMetadata? Held, QuestionAskedMessage Asked)> WaitingQuestions() =>
    [
        .. _pendingQuestions.Values.OrderBy(context => context.Order)
            .Select(context => (TopicId: TopicOf(context), context.Held, context.Asked))
            .Where(waiting => waiting.TopicId is not null)
            .Select(waiting => (waiting.TopicId!, waiting.Held, waiting.Asked))
    ];

    // As an approval's: the card is on a page its asker may not be looking at, and the tap opens its
    // conversation. Only one no topic holds yet opens the app alone, whose page then finds the question.
    private async Task PushQuestionAsync(Account asker, QuestionContext context)
    {
        try
        {
            var session = sessionService.GetSessionByConversationId(context.ConversationId);
            var topicId = TopicOf(context);
            var agentId = session?.AgentId ?? context.Held?.AgentId;
            var spaceSlug = session?.SpaceSlug ?? context.Held?.SpaceSlug ?? SpaceConfig.DefaultSlug;
            var question = context.Asked.Question.Excerpt(StreamService.PushExcerptLength);
            await pushNotifications.SendToPersonAsync(asker, spaceSlug, new PushNotice(
                "Question for you",
                (session?.TopicName ?? context.Held?.Name) is { Length: > 0 } name ? $"{question} ({name})" : question,
                topicId is null ? "/" : $"/{spaceSlug}",
                topicId is not null && agentId is not null
                    ? PushTopic.Of(agentId, topicId, session is null ? context.Held : await threadStore.TopicOfAsync(session))
                    : null));
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to push question {QuestionId} to its asker's devices", context.Asked.QuestionId);
        }
    }
}