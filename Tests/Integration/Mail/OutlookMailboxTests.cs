using System.Net;
using Domain.Contracts;
using Domain.DTOs.Mail;
using McpServerMail.Outlook;
using McpServerMail.Settings;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.Mail;

public sealed class OutlookMailboxTests : MailProviderContract, IAsyncLifetime
{
    private readonly FakeTimeProvider _clock = new(Noon);
    private readonly HttpClient _http = new();
    private FakeGraph _graph = null!;
    private StandInLinks _links = null!;

    public async Task InitializeAsync()
    {
        _graph = await FakeGraph.StartAsync();
        _links = new StandInLinks(_graph);
    }

    public async Task DisposeAsync()
    {
        _http.Dispose();
        await _graph.DisposeAsync();
    }

    // Borrowed once and used until a minute before it ends.
    [Fact]
    public async Task AToken_IsUsedUntilItsEndIsNear()
    {
        var (_, provider) = Link();

        await provider.FoldersAsync(CancellationToken.None);
        _clock.Advance(TimeSpan.FromSeconds(3500));
        await provider.FoldersAsync(CancellationToken.None);
        _links.Lent.ShouldBe(1);

        _clock.Advance(TimeSpan.FromSeconds(60));
        await provider.FoldersAsync(CancellationToken.None);
        _links.Lent.ShouldBe(2);
    }

    // The accounts service is told which token was refused, or it would lend the same one again.
    [Fact]
    public async Task ATokenOutlookRefuses_IsReplacedOnce()
    {
        var (_, provider) = Link();
        await provider.FoldersAsync(CancellationToken.None);
        var first = _links.LastToken;

        _graph.Refuse(first);
        (await provider.FoldersAsync(CancellationToken.None)).ShouldNotBeEmpty();
        _links.LastQuery!.Refused.ShouldBe(MailboxToken.FingerprintOf(first));

        _links.LendsNothingThatOpens = true;
        _graph.Refuse(_links.LastToken);
        await Should.ThrowAsync<MailUnavailableException>(() => provider.FoldersAsync(CancellationToken.None));
        _links.Lent.ShouldBe(3);
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task OutlookAskingToWait_SaysForHowLong(HttpStatusCode status)
    {
        var (_, provider) = Link();
        _graph.Failing = (0, 1, status, 37);

        (await Should.ThrowAsync<MailUnavailableException>(() => provider.FoldersAsync(CancellationToken.None)))
            .RetryAfter.ShouldBe(TimeSpan.FromSeconds(37));
    }

    // The token opens a person's whole mailbox: a way on that names another host, or another path of Graph's, is not
    // followed with it.
    [Theory]
    [InlineData("https://elsewhere.example/v1.0/me/messages")]
    [InlineData("/beta/me/messages")]
    [InlineData("//elsewhere.example/v1.0/")]
    public async Task ACursorLeadingOutsideGraph_IsNotFollowed(string cursor)
    {
        var (_, provider) = Link();

        await Should.ThrowAsync<MailUnavailableException>(() => provider.ChangesAsync("f-inbox", cursor, CancellationToken.None));

        _graph.Asked.ShouldBeEmpty();
    }

    protected override Task<IMailbox> OpenAsync()
    {
        var (mailbox, provider) = Link();
        return Task.FromResult<IMailbox>(new Opened(this, mailbox, provider));
    }

    private (GraphMailbox Mailbox, OutlookMailbox Provider) Link()
    {
        var (link, mailbox) = _links.Link(MailServer.Ana);
        return (mailbox, new OutlookMailbox(
            _http, link, _links, new OutlookSettings { GraphUrl = _graph.Url, PageSize = 10 }, _clock));
    }

    private sealed class Opened(OutlookMailboxTests tests, GraphMailbox mailbox, IMailProvider provider) : IMailbox
    {
        public IMailProvider Provider => provider;
        public string Inbox => "f-inbox";
        public string Archive => "f-archive";
        public string Receive(string subject, DateTimeOffset at) => mailbox.Receive(subject, at);
        public void MarkRead(string id) => mailbox.Mark(id, read: true);
        public void Move(string id, string folder) => mailbox.Move(id, folder);
        public void Erase(string id) => mailbox.Erase(id);
        public void LoseCursors() => mailbox.LoseCursors();
        public void AddFolder(string name, string under) => mailbox.AddFolder(name, under);
        public void RemoveFolder(string id) => mailbox.RemoveFolder(id);
        public void SignInEnds() => tests._links.Refuse(MailboxRefusal.Ended);
        public void GoesAway() => tests._graph.Failing = (0, 1, HttpStatusCode.BadGateway, null);
    }
}