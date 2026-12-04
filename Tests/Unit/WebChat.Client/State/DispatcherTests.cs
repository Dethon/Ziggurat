using Shouldly;
using WebChat.Client.State;

namespace Tests.Unit.WebChat.Client.State;

public class DispatcherTests
{
    private sealed record Increment : IAction;

    private sealed record Unhandled : IAction;

    // The static type at the call site must not decide this: a dispatch reached through an
    // IAction-typed variable still carries an Increment at runtime, and the typed handler
    // exists to react to exactly that.
    [Fact]
    public void Dispatch_ActionTypedAsIAction_StillReachesTheTypedHandler()
    {
        var dispatcher = new Dispatcher();
        var received = new List<string>();
        using var registration = dispatcher.RegisterHandler<Increment>(_ => received.Add("typed"));

        IAction action = new Increment();
        dispatcher.Dispatch(action);

        received.ShouldBe(["typed"]);
    }

    // A page's state is read, reduced and written back one action at a time: the browser runs a page on one
    // thread, and a host that does not (the client's own tests, whose streams end on the pool) must not lose
    // a write to another made meanwhile (a send taken off as its stream ended stayed drawn, in a loaded run).
    [Fact]
    public async Task Dispatch_FromSeveralThreadsAtOnce_LosesNoStoresWrite()
    {
        var dispatcher = new Dispatcher();
        var store = new Store<Counted>(new Counted(0));
        using var registration = dispatcher.RegisterCatchAll(action =>
            store.Dispatch(action, (state, _) => new Counted(state.Count + 1)));
        using var start = new Barrier(8);

        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
        {
            start.SignalAndWait();
            for (var i = 0; i < 20_000; i++)
            {
                dispatcher.Dispatch(new Increment());
            }
        })));

        store.State.Count.ShouldBe(8 * 20_000);
    }

    private sealed record Counted(int Count);

    [Fact]
    public void Dispatch_ActionWithNoTypedHandler_ReachesCatchAll()
    {
        var dispatcher = new Dispatcher();
        var received = new List<IAction>();
        using var registration = dispatcher.RegisterCatchAll(received.Add);

        dispatcher.Dispatch(new Increment());
        dispatcher.Dispatch(new Unhandled());

        received.Select(a => a.GetType()).ShouldBe([typeof(Increment), typeof(Unhandled)]);
    }

    [Fact]
    public void Dispatch_CatchAllRegisteredFirst_RunsBeforeTypedHandler()
    {
        var dispatcher = new Dispatcher();
        var order = new List<string>();
        using var catchAll = dispatcher.RegisterCatchAll(_ => order.Add("catch-all"));
        using var typed = dispatcher.RegisterHandler<Increment>(_ => order.Add("typed"));

        dispatcher.Dispatch(new Increment());

        order.ShouldBe(["catch-all", "typed"]);
    }

    [Fact]
    public void Dispatch_TypedHandlerRegisteredFirst_RunsBeforeCatchAll()
    {
        var dispatcher = new Dispatcher();
        var order = new List<string>();
        using var typed = dispatcher.RegisterHandler<Increment>(_ => order.Add("typed"));
        using var catchAll = dispatcher.RegisterCatchAll(_ => order.Add("catch-all"));

        dispatcher.Dispatch(new Increment());

        order.ShouldBe(["typed", "catch-all"]);
    }

    [Fact]
    public void Dispatch_AfterCatchAllDisposed_DoesNotReachHandler()
    {
        var dispatcher = new Dispatcher();
        var received = new List<IAction>();
        var registration = dispatcher.RegisterCatchAll(received.Add);

        dispatcher.Dispatch(new Increment());
        registration.Dispose();
        dispatcher.Dispatch(new Increment());

        received.Count.ShouldBe(1);
    }

    [Fact]
    public void Dispatch_AfterTypedHandlerDisposed_DoesNotReachHandler()
    {
        var dispatcher = new Dispatcher();
        var received = new List<IAction>();
        var registration = dispatcher.RegisterHandler<Increment>(received.Add);

        dispatcher.Dispatch(new Increment());
        registration.Dispose();
        dispatcher.Dispatch(new Increment());

        received.Count.ShouldBe(1);
    }
}