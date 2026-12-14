using WebChat.Client.Contracts;
using WebChat.Client.State.Toast;

namespace WebChat.Client.State.Question;

// The question card's answer, out of the view so it can be tested, and awaited by the card so its
// controls stay disabled until the hub has it (ApprovalResponder).
public sealed class QuestionResponder(IApprovalService approvalService, IDispatcher dispatcher)
{
    // False when the answer could not be sent: the card stays, with what the person wrote.
    public async Task<bool> AnswerAsync(string questionId, string answer)
    {
        var answered = await approvalService.AnswerQuestionAsync(questionId, answer);

        // A hub answering false is live and has answered: the question is no longer pending, or is
        // not this person's, and either way this card has nothing left to ask.
        if (!answered.IsLive)
        {
            dispatcher.Dispatch(new ShowError(NotLiveToast.Message));
            return false;
        }

        dispatcher.Dispatch(new QuestionResolved(questionId));
        return true;
    }
}