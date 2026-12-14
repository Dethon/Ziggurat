using System.Reactive.Linq;
using Microsoft.AspNetCore.SignalR;
using WebChat.Client.Contracts;
using WebChat.Client.Extensions;
using WebChat.Client.State.Connection;
using WebChat.Client.State.Question;

namespace WebChat.Client.State.Effects;

// A question is told to the pages open as it is asked; one opened afterwards, or between connections
// then, asks the hub what still waits every time it becomes live. That is what marks the row of a
// topic this page has never opened.
public sealed class WaitingQuestionsEffect : IDisposable
{
    private readonly IDisposable _subscription;

    public WaitingQuestionsEffect(
        ConnectionStore connectionStore,
        IApprovalService approvalService,
        Dispatcher dispatcher,
        ILogger<WaitingQuestionsEffect> logger)
    {
        _subscription = connectionStore.StateObservable
            .Where(state => state.Status == ConnectionStatus.Connected)
            .Select(state => state.Epoch)
            .DistinctUntilChanged()
            .Subscribe(_ => CatchUpAsync(approvalService, dispatcher).LogFaults(logger, "waiting questions"));
    }

    private static async Task CatchUpAsync(IApprovalService approvalService, Dispatcher dispatcher)
    {
        try
        {
            var waiting = await approvalService.GetWaitingQuestionsAsync();
            if (waiting.IsLive)
            {
                dispatcher.Dispatch(new WaitingQuestionsReconciled(waiting.Value ?? []));
            }
        }
        catch (HubException)
        {
            // A hub older than this page has no such read, and has said nothing about what waits.
        }
    }

    public void Dispose() => _subscription.Dispose();
}