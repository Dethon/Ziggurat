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
    private readonly FakeTimeProvider _clock = new(_noon);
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

    // One throttled inside a batch, and those that waited for it and were not run, are asked again after the wait it named;
    // what was answered is not.
    [Fact]
    public async Task PutOffInsideABatch_OnlyThatIsAskedAgain()
    {
        var clock = new LeapingClock();
        var (provider, folders) = WithFolders(12, clock);
        _graph.Failing = (7, 1, HttpStatusCode.TooManyRequests, 3);

        var answers = await provider.ChangesAsync(folders, CancellationToken.None);

        answers.Count.ShouldBe(12);
        answers.ShouldAllBe(answer => answer is FolderAnswer.Changed);
        _graph.Batches.ShouldBe([12, 5]);
        _graph.Asked.GroupBy(address => address).Where(asked => asked.Count() > 1).ShouldHaveSingleItem().Count().ShouldBe(2);
        clock.Waits.ShouldBe([TimeSpan.FromSeconds(3)]);
    }

    [Fact]
    public async Task ABatchPutOffWhole_IsAskedAgainWhole()
    {
        var clock = new LeapingClock();
        var (provider, folders) = WithFolders(12, clock);
        _graph.RefusingBatches = (1, 3);

        (await provider.ChangesAsync(folders, CancellationToken.None)).ShouldAllBe(answer => answer is FolderAnswer.Changed);

        _graph.Asked.Count.ShouldBe(12);
        clock.Waits.ShouldBe([TimeSpan.FromSeconds(3)]);
    }

    // What was sent cannot be sent again: only an answer that says it was turned away has it asked twice, and none is taken
    // for a refusal where nobody knows.
    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, 1, 2, ChangeEnd.Done)]
    [InlineData(HttpStatusCode.TooManyRequests, 1000, 1000, ChangeEnd.NotNow)]
    [InlineData(HttpStatusCode.ServiceUnavailable, 1, 1, null)]
    [InlineData(HttpStatusCode.InternalServerError, 1, 1, null)]
    [InlineData(HttpStatusCode.Forbidden, 1, 1, ChangeEnd.Refused)]
    public async Task ADraft_IsSentOnce(HttpStatusCode status, int times, int mostAsked, ChangeEnd? end)
    {
        var (link, _) = _links.Link(MailServer.Ana);
        var provider = Open(link, new LeapingClock());
        var id = (await provider.MakeDraftAsync(new DraftParts { To = [new MailAddress("", "ana@example.com")] }, CancellationToken.None)).Draft!.Envelope.Id;
        _graph.Failing = (0, times, status, 3);

        if (end is { } said)
        {
            (await provider.SendAsync(id, CancellationToken.None)).ShouldBe(new DraftSending(said, said == ChangeEnd.Refused ? "Failing" : null));
        }
        else
        {
            await Should.ThrowAsync<MailUnavailableException>(() => provider.SendAsync(id, CancellationToken.None));
        }

        _graph.Asked.Count(address => address.EndsWith("/send", StringComparison.Ordinal)).ShouldBeInRange(1, mostAsked);
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, 3, 3)]
    [InlineData(HttpStatusCode.TooManyRequests, null, 5)]
    [InlineData(HttpStatusCode.ServiceUnavailable, 3, 3)]
    public async Task AskedToWait_ItWaits_AndAsksAgain(HttpStatusCode status, int? said, int waited)
    {
        var clock = new LeapingClock();
        var (provider, _) = WithFolders(0, clock);
        _graph.Failing = (0, 2, status, said);

        (await provider.FoldersAsync(CancellationToken.None)).ShouldNotBeEmpty();

        clock.Waits.ShouldBe([TimeSpan.FromSeconds(waited), TimeSpan.FromSeconds(waited)]);
    }

    // Longer than anybody should wait: the question fails, and Outlook is asked nothing until then, by nobody.
    [Fact]
    public async Task AskedToWaitForLong_ItIsLeftAlone_UntilThen()
    {
        var clock = new LeapingClock();
        var (provider, folders) = WithFolders(2, clock);
        _graph.Failing = (0, 1, HttpStatusCode.TooManyRequests, 3600);

        await Should.ThrowAsync<MailUnavailableException>(() => provider.FoldersAsync(CancellationToken.None));
        await Should.ThrowAsync<MailUnavailableException>(() => provider.ChangesAsync(folders, CancellationToken.None));
        _graph.Asked.Count.ShouldBe(1);
        clock.Waits.ShouldBeEmpty();

        clock.Leap(TimeSpan.FromHours(1));
        (await provider.FoldersAsync(CancellationToken.None)).ShouldNotBeEmpty();
    }

    // A file goes on from what Outlook has of it, and no part of it is sent for good twice.
    [Fact]
    public async Task APartOfAFilePutOff_GoesOnFromWhatWasTaken()
    {
        var clock = new LeapingClock();
        var (link, mailbox) = _links.Link(MailServer.Ana);
        var provider = Open(link, clock);
        var id = mailbox.Draft("x");
        var bytes = new byte[8_000_000];
        new Random(1).NextBytes(bytes);
        _graph.UploadsPutOff = 2;

        (await provider.AttachAsync(id, new DraftAttachment("a.bin", "application/octet-stream", bytes), CancellationToken.None))
            .ShouldBe(ChangeEnd.Done);

        mailbox.FilesOf(id).ShouldHaveSingleItem().Bytes.ShouldBe(bytes);
        clock.Waits.ShouldBe([TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1)]);

        _graph.UploadsPutOff = 1_000;
        await Should.ThrowAsync<MailUnavailableException>(
            () => provider.AttachAsync(id, new DraftAttachment("b.bin", "application/octet-stream", bytes), CancellationToken.None));
        mailbox.FilesOf(id).ShouldHaveSingleItem();
    }

    // Outlook takes four at once for one mailbox, and a batch of 20.
    [Fact]
    public async Task ManyFolders_GoInBatchesOfTwenty_FourAtATime()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (provider, folders) = WithFolders(110, TimeProvider.System);
        _graph.Holding = release.Task;

        var asked = provider.ChangesAsync(folders, CancellationToken.None);
        await Eventually.Until(() => _graph.MostAtOnce == 4, "four batches under way");
        release.SetResult();

        (await asked).Count.ShouldBe(110);
        _graph.Batches.Order().ShouldBe([10, 20, 20, 20, 20, 20]);
        _graph.MostAtOnce.ShouldBe(4);
        _graph.Asked.Distinct().Count().ShouldBe(110);
    }

    [Fact]
    public async Task AnAccountWithNoMailbox_IsSaidToHaveNone()
    {
        var link = _links.Link(MailServer.Ana, mailbox: new GraphMailbox { HasNoMailbox = true }).Link;

        await Should.ThrowAsync<NoMailboxException>(() => Open(link, _clock).FoldersAsync(CancellationToken.None));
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

        await Should.ThrowAsync<MailUnavailableException>(
            () => provider.ChangesAsync([new FolderCursor("f-inbox", cursor)], CancellationToken.None));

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
        return (mailbox, Open(link, _clock));
    }

    private OutlookMailbox Open(LinkedMailbox link, TimeProvider clock)
    {
        var settings = new OutlookSettings { GraphUrl = _graph.Url, PageSize = 10 };
        return new OutlookMailbox(new GraphCalls(_http, link, _links, settings, clock), settings);
    }

    private (OutlookMailbox Provider, IReadOnlyList<FolderCursor> Folders) WithFolders(int count, TimeProvider clock)
    {
        var (link, mailbox) = _links.Link(MailServer.Ana);
        return (Open(link, clock), [.. Enumerable.Range(1, count).Select(i => new FolderCursor(mailbox.AddFolder($"folder {i}"), null))]);
    }

    // Whoever waits on it finds the time gone by.
    private sealed class LeapingClock : TimeProvider
    {
        private readonly Lock _gate = new();
        private readonly List<TimeSpan> _waits = [];
        private DateTimeOffset _now = _noon;

        public IReadOnlyList<TimeSpan> Waits
        {
            get
            {
                lock (_gate)
                {
                    return [.. _waits];
                }
            }
        }

        public override DateTimeOffset GetUtcNow()
        {
            lock (_gate)
            {
                return _now;
            }
        }

        public void Leap(TimeSpan by)
        {
            lock (_gate)
            {
                _now += by;
            }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            lock (_gate)
            {
                _waits.Add(dueTime);
                _now += dueTime;
            }

            return base.CreateTimer(callback, state, TimeSpan.Zero, period);
        }
    }

    private sealed class Opened(OutlookMailboxTests tests, GraphMailbox mailbox, IMailProvider provider) : IMailbox
    {
        public IMailProvider Provider => provider;
        public string Inbox => "f-inbox";
        public string Archive => "f-archive";
        public string Receive(string subject, DateTimeOffset at, string text, string html, params IReadOnlyList<ProviderFile> files) =>
            mailbox.Receive(subject, at, text: text, html: html, files:
            [
                .. files.Select(file => new GraphFile(file.Name, file.Bytes)
                {
                    IsInline = file.IsInline,
                    Within = file.Subject is null ? null : ("Bruno <bruno@example.org>", file.Subject, file.Text ?? "")
                })
            ]);
        public bool IsRead(string id) => mailbox.IsRead(id);
        public bool IsFlagged(string id) => mailbox.IsFlagged(id);
        public string FolderOf(string id) => mailbox.FolderOf(id);
        public void MarkRead(string id) => mailbox.Mark(id, read: true);
        public void Move(string id, string folder) => mailbox.Move(id, folder);
        public void Erase(string id) => mailbox.Erase(id);
        public void LoseCursors() => mailbox.LoseCursors();
        public void AddFolder(string name, string under) => mailbox.AddFolder(name, under);
        public void RemoveFolder(string id) => mailbox.RemoveFolder(id);
        public (string To, string Cc, string Bcc, string Subject) Shown(string draft) =>
            mailbox.Shown(draft) is var (to, cc, bcc, subject, _) ? (to, cc, bcc, subject) : default;
        public void Rewrite(string draft, string subject) => mailbox.Write(draft, subject);
        public void Send(string draft) => mailbox.Send(draft);
        public void SignInEnds() => tests._links.Refuse(MailboxRefusal.Ended);
        public void GoesAway() => tests._graph.Failing = (0, 1, HttpStatusCode.BadGateway, null);
    }
}