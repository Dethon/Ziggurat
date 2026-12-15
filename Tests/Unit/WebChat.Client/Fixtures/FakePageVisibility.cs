using WebChat.Client.Contracts;

namespace Tests.Unit.WebChat.Client.Fixtures;

public sealed class FakePageVisibility : IPageVisibility
{
    private volatile bool _hidden;

    public bool Hidden
    {
        get => _hidden;
        set => _hidden = value;
    }

    public ValueTask<bool> IsHiddenAsync() => ValueTask.FromResult(_hidden);
}