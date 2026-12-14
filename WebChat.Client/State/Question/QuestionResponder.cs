using WebChat.Client.Contracts;
using WebChat.Client.State.Toast;

namespace WebChat.Client.State.Question;

// The question card's answer, out of the view so it can be tested, and awaited by the card so its
// controls stay disabled until the hub has it (ApprovalResponder).
public sealed class QuestionResponder(IApprovalService approvalService, IDispatcher dispatcher)
{
    // False when the answer could not be sent: the card stays, with what the person wrote.
    public async Task<bool> AnswerAsync(string topicId, string questionId, string answer)
    {
        var answered = await approvalService.AnswerQuestionAsync(questionId, answer);
        if (!answered.IsLive)
        {
            dispatcher.Dispatch(new ShowError(NotLiveToast.Message));
            return false;
        }

        if (answered.Value)
        {
            dispatcher.Dispatch(new QuestionResolved(questionId));
            return true;
        }

        // Refused: the question is gone, or it still waits and is not this person's to answer. Only
        // the hub knows which, so the topic's cards become what it says still waits.
        var pending = await approvalService.GetPendingQuestionsForTopicAsync(topicId);
        if (pending.IsLive)
        {
            dispatcher.Dispatch(new TopicQuestionsReconciled(topicId, pending.Value ?? []));
        }

        return false;
    }
}