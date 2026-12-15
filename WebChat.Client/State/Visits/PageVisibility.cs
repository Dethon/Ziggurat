using System.Reactive.Disposables;

namespace WebChat.Client.State.Visits;

// Whether the page is being looked at, as its script last said (visibilityHelper): a tab behind another,
// a window minimised and a phone's app behind another are not. Taken as looked at until told otherwise.
public sealed class PageVisibility : IDisposable
{
    private readonly IDisposable _registrations;
    private volatile bool _isVisible = true;

    public PageVisibility(Dispatcher dispatcher)
    {
        _registrations = new CompositeDisposable(
            dispatcher.RegisterHandler<PageHidden>(_ => _isVisible = false),
            dispatcher.RegisterHandler<PageOpenedHidden>(_ => _isVisible = false),
            dispatcher.RegisterHandler<PageVisible>(_ => _isVisible = true));
    }

    public bool IsVisible => _isVisible;

    public void Dispose() => _registrations.Dispose();
}