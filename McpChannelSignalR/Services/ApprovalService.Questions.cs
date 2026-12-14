using System.Collections.Concurrent;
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
        AskQuestionParams p, Account? asker = null, CancellationToken ct = default)
    {
        var questionId = OwnIdOf(p.QuestionId);
        var context = new QuestionContext
        {
            ConversationId = p.ConversationId,
            Asked = new QuestionAskedMessage(questionId, p.Question, p.Choices, asker?.UserId),
            Asker = asker,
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

    public bool IsQuestionPending(string questionId) => _pendingQuestions.ContainsKey(questionId);

    // Whose question it is: the one account that may answer it. Null for a turn acting for nobody.
    public Account? AskerOfQuestion(string questionId) =>
        _pendingQuestions.TryGetValue(questionId, out var context) ? context.Asker : null;

    // Every question a topic still waits on, oldest first: what a page joining it, or back on it, draws.
    public IReadOnlyList<QuestionAskedMessage> PendingQuestionsForTopic(string topicId) =>
        [.. QuestionsOf(topicId).Select(kv => kv.Value.Asked)];

    private async Task EndQuestionsOfTopicAsync(string topicId)
    {
        foreach (var (questionId, _) in QuestionsOf(topicId))
        {
            if (!_pendingQuestions.TryRemove(questionId, out var context))
            {
                continue;
            }

            await NotifyQuestionResolvedAsync(context);
            context.TrySetAnswer(null);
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

    private async Task NotifyQuestionResolvedAsync(QuestionContext context)
    {
        if (TopicOf(context) is { } topicId)
        {
            await TellTopicAsync(
                topicId, "OnQuestionResolved",
                spaceSlug => new QuestionResolvedNotification(topicId, context.Asked.QuestionId, spaceSlug));
        }
    }

    // As an approval's: the card is on a page its asker may not be looking at. With no session there is
    // no conversation to open, so the tap opens the app, whose page then finds the question.
    private async Task PushQuestionAsync(Account asker, QuestionContext context)
    {
        try
        {
            var session = sessionService.GetSessionByConversationId(context.ConversationId);
            var spaceSlug = session?.SpaceSlug ?? SpaceConfig.DefaultSlug;
            var question = context.Asked.Question.Excerpt(StreamService.PushExcerptLength);
            await pushNotifications.SendToPersonAsync(asker, spaceSlug, new PushNotice(
                "Question for you",
                session?.TopicName is { Length: > 0 } name ? $"{question} ({name})" : question,
                session is null ? "/" : $"/{spaceSlug}",
                session is not null && TopicOf(context) is { } topicId ? new PushTopic(session.AgentId, topicId) : null));
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to push question {QuestionId} to its asker's devices", context.Asked.QuestionId);
        }
    }
}