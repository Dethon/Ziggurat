using System.Net.Http.Json;
using Domain.DTOs.Admin;
using Domain.DTOs.Channel;
using Microsoft.Playwright;

namespace Tests.E2E.Fixtures;

// One collection's view of the shared WebChat stack. The containers live in WebChatStack and are
// refcounted across every collection below, as is the one browser the base class launches. What a
// fixture instance owns for itself is the contexts it made, its slice of user identities and its
// space — so CreatePageAsync never closes a page a concurrently-running collection is still driving.
public class WebChatE2EFixture : E2EFixtureBase
{
    private WebChatStack? _stack;

    private WebChatStack Stack =>
        _stack ?? throw new InvalidOperationException("Stack not acquired. Call InitializeAsync first.");

    // The collection's own space, so its conversations are not in the sidebar the collection
    // running beside it is reading. Tests navigate here and nowhere else.
    public string WebChatUrl =>
        _stack is { WebChatUrl: { Length: > 0 } url } ? url + _space : "";

    // The default space, which is where a review copy's topic is minted (another channel's
    // conversation carries no space of WebChat's). Only the Sugary collection goes there.
    public string DefaultSpaceUrl => _stack?.WebChatUrl ?? "";

    public string SugaryUrl => _stack?.SugaryUrl ?? "";

    public string SugaryMcpEndpoint => _stack?.SugaryMcpEndpoint ?? "";

    // The apps server's /mcp and the vault's, and the port the stack's Caddy answers the apps domain on.
    public string AppsMcpEndpoint => _stack?.AppsMcpEndpoint ?? "";
    public string VaultMcpEndpoint => _stack?.VaultMcpEndpoint ?? "";
    public int AppsPort => Stack.AppsPort;

    // The account a user index signs in as, which a test reaching the Sugary server past the proxy
    // names in the session check's headers.
    public Account AccountFor(int userIndex) => Stack.AccountFor(userIndex);

    public Task<string> RedisAsync(params string[] command) => Stack.RedisAsync(command);

    public Task PutVaultFileAsync(string vaultPath, byte[] bytes) => Stack.PutVaultFileAsync(vaultPath, bytes);

    public Task<IReadOnlyList<string>> AgentLogAsync() => Stack.AgentLogAsync();

    public IReadOnlyList<Tests.Integration.Fixtures.FakeOpenRouter.Request> ModelRequests => Stack.ModelRequests;
    public Task<IReadOnlyList<string>> ChannelLogAsync() => Stack.ChannelLogAsync();

    // Scoped to this collection's space, so a test says what the transcriber answers without
    // knowing that another collection is dictating beside it.
    public string Transcript
    {
        get => Stack.TranscriptFor(_space);
        set => Stack.SetTranscript(_space, value);
    }

    public int TranscriptionStatus
    {
        get => Stack.StatusFor(_space);
        set => Stack.SetTranscriptionStatus(_space, value);
    }

    public byte[]? LastAudio => Stack.LastAudioFor(_space);

    public TimeSpan RecordingCap => Stack.RecordingCap;

    // Walks this collection's own block of user identities, one per test and never back: see
    // WebChatStack for what a reused identity costs.
    private int _userIndex = -1;
    private int _userBlock;
    private string _space = "";

    public int NextUserIndex()
    {
        var next = Interlocked.Increment(ref _userIndex);
        return next < WebChatStack.UsersPerCollection
            ? _userBlock + next
            : throw new InvalidOperationException(
                $"this collection has handed out its {WebChatStack.UsersPerCollection} users: raise {nameof(WebChatStack.UsersPerCollection)}");
    }

    // Every page of the chat client is behind the session check, so a test's page carries its
    // user's session before it opens anything: the account for that index, made on first asking,
    // signed in by a minted session rather than a passkey ceremony.
    public async Task<IPage> CreateSignedInPageAsync(
        int userIndex, bool hasTouch = false, bool isMobile = false, bool withServiceWorker = false) =>
        await CreatePageSignedInAsync(Stack.SessionFor(userIndex), hasTouch, isMobile, withServiceWorker);

    // A page signed in by a session the test minted itself, for a person the stack's users are not —
    // an owner, say, since every one of them is a member.
    public async Task<IPage> CreatePageSignedInAsync(
        string session, bool hasTouch = false, bool isMobile = false, bool withServiceWorker = false)
    {
        var page = await CreatePageAsync(hasTouch, isMobile, withServiceWorker);
        await page.Context.AddCookiesAsync(
        [
            new Cookie
            {
                Name = SessionCookieName,
                Value = session,
                Url = Stack.WebChatUrl,
                HttpOnly = true,
                SameSite = SameSiteAttribute.Lax
            }
        ]);
        return page;
    }

    // What a page the collection's tests hand on to each other is: a member's chat, for a phone or not
    // (StandingPage), or the admin area of an owner, of the home or of the second household (OwnersPage).
    internal readonly record struct PageKind(bool HasTouch, bool IsMobile, bool IsOwners = false, bool IsElsewhere = false)
    {
        public static PageKind Owner => new(false, false, IsOwners: true);
        public static PageKind OwnerElsewhere => Owner with { IsElsewhere = true };
    }

    // Such a page: whose it is, the agent it opened on, and the page of the person's other device, once a test
    // asked for it.
    internal sealed record Standing(IPage Page, PageKind Kind, string Person)
    {
        public string? AgentId { get; set; }
        public IPage? OtherDevice { get; set; }
    }

    private readonly List<Standing> _standing = [];
    private readonly List<Standing> _lent = [];

    // Taken, it is nobody's until it is kept again. Null where none of the kind is standing.
    internal Standing? TakeStandingPage(PageKind kind)
    {
        var stood = _standing.LastOrDefault(page => page.Kind == kind);
        if (stood is not null)
        {
            _standing.Remove(stood);
            _lent.Add(stood);
        }

        return stood;
    }

    // Set aside: a test that makes a page of its own closes the fixture's others, and not these.
    internal async Task<Standing> CreateStandingPageAsync(PageKind kind)
    {
        var (person, session) = kind.IsOwners ? await OwnerAsync(kind.IsElsewhere) : member();
        var page = await CreatePageSignedInAsync(session, kind.HasTouch, kind.IsMobile);
        SetAside(page.Context);
        var standing = new Standing(page, kind, person);
        _lent.Add(standing);
        return standing;

        (string, string) member()
        {
            var user = NextUserIndex();
            return (NameOf(user), Stack.SessionFor(user));
        }
    }

    // The stack's people are members; an owner is made, as the operator's command makes one.
    private async Task<(string Person, string Session)> OwnerAsync(bool elsewhere)
    {
        var name = $"Owner {Guid.NewGuid().ToString("N")[..6]}";
        return (name, (await Stack.PersonAsync(name, "owner", elsewhere)).Session);
    }

    // Not opened yet the first time: the page is blank.
    internal async Task<IPage> OtherDeviceStandingByAsync(IPage page)
    {
        var standing = _lent.Single(lent => lent.Page == page);
        if (standing.OtherDevice is null)
        {
            var context = await OtherDeviceOfAsync(page);
            SetAside(context);
            standing.OtherDevice = await context.NewPageAsync();
        }

        return standing.OtherDevice;
    }

    internal void KeepStandingPage(Standing standing)
    {
        _lent.Remove(standing);
        _standing.Add(standing);
    }

    internal async Task CloseStandingPageAsync(Standing standing)
    {
        _lent.Remove(standing);
        await CloseAsync(standing.Page.Context);
        if (standing.OtherDevice is { } other)
        {
            await CloseAsync(other.Context);
        }
    }

    public const string SessionCookieName = "ziggurat_session";

    // Somebody else's context beside a page of the fixture's, which keeps one page of its own at a time where
    // a test of two people needs both at once. The caller closes it.
    //
    // Its worker is blocked, as the fixture's own pages' is (CreatePageAsync), and for one reason more: as it
    // activates, the published worker navigates every accounts page open in its context to itself again, and
    // under load it activated late enough to interrupt a test's own navigation of such a page.
    public async Task<IBrowserContext> ContextOfAsync(IPage beside, string session)
    {
        var context = await beside.Context.Browser!.NewContextAsync(new BrowserNewContextOptions
        {
            IgnoreHTTPSErrors = true, ServiceWorkers = ServiceWorkerPolicy.Block
        });
        await context.AddCookiesAsync(
        [
            new Cookie
            {
                Name = SessionCookieName, Value = session, Url = WebChatUrl, HttpOnly = true, SameSite = SameSiteAttribute.Lax
            }
        ]);
        return context;
    }

    // The page's person on a device of theirs that kept nothing of it. The caller closes it.
    public async Task<IBrowserContext> OtherDeviceOfAsync(IPage page) =>
        await ContextOfAsync(page, (await page.Context.CookiesAsync()).Single(c => c.Name == SessionCookieName).Value);

    public static string NameOf(int userIndex) => WebChatStack.NameOf(userIndex);

    // A person of the home household a test makes for itself, by name and role (owner or member):
    // their id and a signed-in session.
    public Task<(string UserId, string Session)> PersonAsync(string name, string role) => Stack.PersonAsync(name, role);

    // A person of the stack's second household, for a test that changes who that household's people
    // are: the hub has every open page of a household renew its connection on such a change, so it is
    // made where no other collection has a page open.
    public Task<(string UserId, string Session)> PersonElsewhereAsync(string name, string role) =>
        Stack.PersonAsync(name, role, elsewhere: true);

    // What one of that household's owners changes of a member of it, for a test about what the change does: the
    // page it is changed on is HouseholdMembersE2ETests'.
    public async Task EditElsewhereAsync(string ownersSession, string memberId, MemberEdit edit)
    {
        using var client = new HttpClient(new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator,
            UseCookies = false
        })
        { BaseAddress = new Uri(DefaultSpaceUrl) };
        using var request = new HttpRequestMessage(HttpMethod.Put, AdminProtocol.Member(memberId));
        request.Content = JsonContent.Create(edit);
        request.Headers.Add(AdminProtocol.RequestHeader, AdminProtocol.RequestHeaderValue);
        request.Headers.Add("Cookie", $"{SessionCookieName}={ownersSession}");
        using var answer = await client.SendAsync(request);
        if (!answer.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"The member was not changed: {answer.StatusCode} {await answer.Content.ReadAsStringAsync()}");
        }
    }

    public string ElsewhereHousehold => Stack.ElsewhereHousehold;

    // The accounts service's commands, for a test that needs a link or a command as the operator runs it.
    public Task<(int Exit, string Output)> AccountsAsync(params string[] args) => Stack.AccountsAsync(args);

    protected override Task BuildImagesAsync(CancellationToken ct) => WebChatStack.EnsureImagesAsync(ct);

    protected override async Task StartContainersAsync(CancellationToken ct)
    {
        _stack = await WebChatStack.AcquireAsync(ct);
        (_userBlock, _space) = _stack.ReserveSlice();
    }

    protected override Task StopContainersAsync() => WebChatStack.ReleaseAsync();
}

// The WebChat E2E classes are split across collections so they run at once against the one stack
// rather than as a single serial chain, which was the run's critical path.
//
// The split is by length, because a collection is what xUnit serializes and the run is as long as
// its longest chain. Three chains used to finish together at around forty-six seconds each — the
// chat classes, the gesture suites and the dictation cases — so shortening any one of them alone
// moved nothing.
//
// What used to make a split expensive was a browser per collection; the base class shares one now. What
// used to make the dictation cases unsplittable was the stub's single transcript, which is now kept per
// space. What a split still costs is an app start: a collection's tests hand one page on (StandingPage),
// so the tests of a phone sit together, those of two people sit together, and a class joins the collection
// whose pages it can take.
[CollectionDefinition(WebChatE2ECollections.Chat)]
public class WebChatE2EChatCollection : ICollectionFixture<WebChatE2EFixture>;

[CollectionDefinition(WebChatE2ECollections.Dictation)]
public class WebChatE2EDictationCollection : ICollectionFixture<WebChatE2EFixture>;

[CollectionDefinition(WebChatE2ECollections.DictationMicrophone)]
public class WebChatE2EDictationMicrophoneCollection : ICollectionFixture<WebChatE2EFixture>;

[CollectionDefinition(WebChatE2ECollections.Hearth)]
public class WebChatE2EHearthCollection : ICollectionFixture<WebChatE2EFixture>;

[CollectionDefinition(WebChatE2ECollections.Flick)]
public class WebChatE2EFlickCollection : ICollectionFixture<WebChatE2EFixture>;

[CollectionDefinition(WebChatE2ECollections.DictationComposer)]
public class WebChatE2EDictationComposerCollection : ICollectionFixture<WebChatE2EFixture>;

[CollectionDefinition(WebChatE2ECollections.HearthTap)]
public class WebChatE2EHearthTapCollection : ICollectionFixture<WebChatE2EFixture>;

[CollectionDefinition(WebChatE2ECollections.Topics)]
public class WebChatE2ETopicsCollection : ICollectionFixture<WebChatE2EFixture>;

[CollectionDefinition(WebChatE2ECollections.Attachments)]
public class WebChatE2EAttachmentsCollection : ICollectionFixture<WebChatE2EFixture>;

[CollectionDefinition(WebChatE2ECollections.Sugary)]
public class WebChatE2ESugaryCollection : ICollectionFixture<WebChatE2EFixture>;

// The household's admin pages but its settings: each class makes its own owner and changes only what
// it made, so they never needed the chat classes' line — only the settings page, which renames the
// household a chat case reads, stays in Chat.
[CollectionDefinition(WebChatE2ECollections.Admin)]
public class WebChatE2EAdminCollection : ICollectionFixture<WebChatE2EFixture>;

// Steering a queued message into a held reply, a reply rolled again, and the household's apps.
[CollectionDefinition(WebChatE2ECollections.People)]
public class WebChatE2EPeopleCollection : ICollectionFixture<WebChatE2EFixture>;

// The chat's turns, out of the Chat collection, which keeps only the cases reading
// the household's name and agents beside the settings page that changes them.
[CollectionDefinition(WebChatE2ECollections.Conversation)]
public class WebChatE2EConversationCollection : ICollectionFixture<WebChatE2EFixture>;

[CollectionDefinition(WebChatE2ECollections.SignIn)]
public class WebChatE2ESignInCollection : ICollectionFixture<WebChatE2EFixture>;

// The admin pages and the people classes, each split once more by length: their classes make their
// own owners and people and change only what they made, so neither half waits on the other.
[CollectionDefinition(WebChatE2ECollections.Sharing)]
public class WebChatE2ESharingCollection : ICollectionFixture<WebChatE2EFixture>;

[CollectionDefinition(WebChatE2ECollections.Members)]
public class WebChatE2EMembersCollection : ICollectionFixture<WebChatE2EFixture>;

[CollectionDefinition(WebChatE2ECollections.DictationStrip)]
public class WebChatE2EDictationStripCollection : ICollectionFixture<WebChatE2EFixture>;

[CollectionDefinition(WebChatE2ECollections.Page)]
public class WebChatE2EPageCollection : ICollectionFixture<WebChatE2EFixture>;

[CollectionDefinition(WebChatE2ECollections.Approvals)]
public class WebChatE2EApprovalsCollection : ICollectionFixture<WebChatE2EFixture>;

[CollectionDefinition(WebChatE2ECollections.ListScroll)]
public class WebChatE2EListScrollCollection : ICollectionFixture<WebChatE2EFixture>;

[CollectionDefinition(WebChatE2ECollections.DictationLong)]
public class WebChatE2EDictationLongCollection : ICollectionFixture<WebChatE2EFixture>;

// Rewriting a conversation, and the short cases of a turn that waits on an approval, out of Approvals.
[CollectionDefinition(WebChatE2ECollections.Rewrites)]
public class WebChatE2ERewritesCollection : ICollectionFixture<WebChatE2EFixture>;

// The app opened again, its second half. The twenty-fourth, which fills the slices the stack has
// (WebChatCollectionSliceTests): a further collection needs a space name and CollectionSlices raised.
[CollectionDefinition(WebChatE2ECollections.Queue)]
public class WebChatE2EQueueCollection : ICollectionFixture<WebChatE2EFixture>;

// An app space opened from WebChat's space switcher, its origin on the apps domain: a browser of its own,
// which maps that domain to the stack's Caddy (an app's link names no port, and Chromium takes the rule per
// process). The twenty-fifth slice.
[CollectionDefinition(WebChatE2ECollections.AppSpaces)]
public class WebChatE2EAppSpacesCollection : ICollectionFixture<AppSpacesE2EFixture>;

public sealed class AppSpacesE2EFixture : WebChatE2EFixture
{
    protected override IReadOnlyList<string>? OwnBrowserArgs =>
        [$"--host-resolver-rules=MAP *.{WebChatStack.AppsDomain} 127.0.0.1:{AppsPort}"];
}

public static class WebChatE2ECollections
{
    public const string Chat = "WebChatE2E.Chat";
    public const string Dictation = "WebChatE2E.Dictation";
    public const string Hearth = "WebChatE2E.Hearth";
    public const string Flick = "WebChatE2E.Flick";
    public const string DictationComposer = "WebChatE2E.DictationComposer";
    public const string HearthTap = "WebChatE2E.HearthTap";
    public const string Topics = "WebChatE2E.Topics";
    public const string Attachments = "WebChatE2E.Attachments";
    public const string DictationMicrophone = "WebChatE2E.DictationMicrophone";
    public const string Sugary = "WebChatE2E.Sugary";
    public const string Admin = "WebChatE2E.Admin";
    public const string People = "WebChatE2E.People";
    public const string Conversation = "WebChatE2E.Conversation";
    public const string SignIn = "WebChatE2E.SignIn";
    public const string Sharing = "WebChatE2E.Sharing";
    public const string Members = "WebChatE2E.Members";
    public const string DictationStrip = "WebChatE2E.DictationStrip";
    public const string Page = "WebChatE2E.Page";
    public const string Approvals = "WebChatE2E.Approvals";
    public const string ListScroll = "WebChatE2E.ListScroll";
    public const string DictationLong = "WebChatE2E.DictationLong";
    public const string Rewrites = "WebChatE2E.Rewrites";
    public const string Queue = "WebChatE2E.Queue";
    public const string AppSpaces = "WebChatE2E.AppSpaces";
}