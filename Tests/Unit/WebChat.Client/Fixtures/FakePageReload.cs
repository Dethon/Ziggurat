using WebChat.Client.Contracts;

namespace Tests.Unit.WebChat.Client.Fixtures;

public sealed class FakePageReload : IPageReload
{
    public int Reloads { get; private set; }

    public void Reload() => Reloads++;
}