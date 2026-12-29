using Domain.Contracts;
using Microsoft.Playwright;

namespace Infrastructure.Clients.Browser;

// Everything between "something may have moved this tab" and "this is what stands there", whatever moved it: a
// browse's load, a gesture, a step back, a window a click opened. Each page the tab is sent on to is followed, one
// that never answers is waited for once, and the last is read once it is there, still, and past a check that clears
// itself. What it came to is told one way, as a Landing.
internal sealed class PageArrival : IDisposable
{
    private const int MaxHops = 3;

    private readonly TabWorkContext _tab;
    private readonly TimeSpan _patience;
    private readonly MainFrameNavigationWatch _watch;

    // Set where the page standing at the start is known to whoever called: only what replaces it is news.
    private string? _mark;
    private int _hops;
    private bool _stalled;
    private StandingWall? _wall;
    private int? _httpStatus;

    // patience: how long each page the tab is sent on to is given to answer.
    private PageArrival(TabWorkContext tab, TimeSpan patience)
    {
        _tab = tab;
        _patience = patience;
        _watch = new MainFrameNavigationWatch(tab.Page);
    }

    // Whatever comes to stand there is to be read: a load, a window, a page nobody has read. Before the load: a
    // page's inline script can send it on before the load has returned.
    public static PageArrival AtNewPage(TabWorkContext tab, TimeSpan patience) => new(tab, patience);

    // Before what may move the tab off a page already told of: a watch begun after it races the navigation.
    public static async Task<PageArrival> FromKnownPageAsync(TabWorkContext tab, TimeSpan patience)
    {
        var arrival = new PageArrival(tab, patience);
        try
        {
            await arrival.MarkAsync();
            return arrival;
        }
        catch
        {
            arrival.Dispose();
            throw;
        }
    }

    // Asked for and not answered yet.
    public bool IsUnderWay => _watch.InFlight;

    // What the load that moved the tab was answered with, where there was one and it says anything of what stands.
    public IResponse? Response { get; private set; }

    public Landing Landing => _tab.Landing with { Stalled = _stalled, Wall = _wall?.Told, HttpStatus = _httpStatus };

    // Whoever moved the tab was given its answer, and what is answered is a new document. Null for a move within the
    // one there, which asks for nothing.
    public void Answered(IResponse? response)
    {
        Response = response;
        if (response is not null)
        {
            _tab.Replaced = true;
        }
    }

    // Whoever moved the tab waited for the answer itself, and it never came: nothing waits for it a second time.
    public void GiveUp() => _stalled = true;

    // The load moved only within the document it found, or was never answered: what stood there still does, and so
    // do its refs.
    public void KeptItsDocument() => _tab.Replaced = false;

    // Each page the tab sends itself to, until it stays on one. As it stands then: not yet still.
    public async Task<Landing> FollowAsync(CancellationToken ct)
    {
        while (await TakeHopAsync(ct))
        {
        }

        await LookAsync();
        return Landing;
    }

    // What the tab came to, there and still. A page already told of that stays costs nothing more.
    public async Task<Landing> SettleAsync(CancellationToken ct)
    {
        if (_stalled)
        {
            await _watch.UnsayLeavingAsync();
        }

        var landing = await FollowAsync(ct);
        if (_mark is not null && landing is { NewDocument: false, AddressMoved: false })
        {
            return landing;
        }

        await StandStillAsync(ct);
        if (_mark is not null && !Landing.NewDocument)
        {
            return Landing;
        }

        if ((await PastTheWallAsync(ct)).Cleared)
        {
            await StandStillAsync(ct);
        }

        _httpStatus = await SettledStatusAsync(_tab.Page, Response, sentOn: _hops > 0 || _watch.ArrivedAgain);
        return Landing;
    }

    // The check standing in the page's place, once one that clears itself had its time; Cleared where one did, and
    // the document read before is gone. One found standing is not asked of again.
    public async Task<(StandingWall? Wall, bool Cleared)> PastTheWallAsync(CancellationToken ct)
    {
        if (_wall is not null)
        {
            return (_wall, false);
        }

        (_wall, var cleared) = await BotWalls.SettleAsync(_tab.Page, _tab.WallPatience, ct);
        if (cleared)
        {
            // The page behind the check, under the same address: what the check answered says nothing of it.
            Response = null;
            _tab.Replaced = true;
            await PageSettling.ReadyAsync(_tab.Page);
        }

        return (_wall, cleared);
    }

    public void Dispose() => _watch.Dispose();

    // A settled-looking page may already have sent itself on (a slow bot check): read then, it is the check that
    // is read.
    private async Task StandStillAsync(CancellationToken ct)
    {
        if (!_stalled)
        {
            await PageSettling.ReadyAsync(_tab.Page);
        }

        do
        {
            await PageSettling.StillAsync(_tab.Page, ct);
        } while (await TakeHopAsync(ct));

        await LookAsync();
    }

    private async Task<bool> TakeHopAsync(CancellationToken ct)
    {
        if (_stalled || _hops >= MaxHops || !await _watch.IsLeavingAsync())
        {
            return false;
        }

        _hops++;
        if (!await _watch.WaitAsync(_patience, ct))
        {
            // Never answered: the page left standing is read, and nothing waits for it a second time.
            await _watch.UnsayLeavingAsync();
            _stalled = true;
            return false;
        }

        if (_mark is null)
        {
            _tab.Replaced = true;
        }

        await PageSettling.ReadyAsync(_tab.Page);
        return true;
    }

    private const string DocumentMark = "__zigguratActedOn";

    // An expando dies with its document, which a form posting to its own address replaces under one url. This
    // arrival's own: a page gone back to may come back with the mark an earlier one left on it.
    private async Task MarkAsync()
    {
        var mark = Guid.NewGuid().ToString("N");
        // What the page said of leaving before is not what moves it now, and is unsaid here.
        await _tab.Page.EvaluateAsync(
            $"mark => {{ document.{DocumentMark} = mark; {MainFrameNavigationWatch.Unsaid} }}", mark);
        _mark = mark;
    }

    private async Task LookAsync()
    {
        if (_mark is null || _tab.Replaced is true)
        {
            return;
        }

        // Between two documents, the one that follows is new.
        _tab.Replaced = !await _tab.Page.EvaluateAsync<bool>($"mark => document.{DocumentMark} === mark", _mark)
            .IfBetweenDocumentsAsync(false);
    }

    // The committed response's status, unless the page has since navigated itself on (sentOn: the address does not
    // tell of a page that reloaded itself) or the load gave no response: then only the page can say, and one that
    // cannot (an image document, a torn-down context) keeps the load's.
    internal static async Task<int?> SettledStatusAsync(BoundedPage page, IResponse? response, bool sentOn = false)
    {
        if (!sentOn && response is not null && page.Url == response.Url)
        {
            return response.Status;
        }

        try
        {
            return await page.EvaluateAsync<int?>(
                "() => performance.getEntriesByType('navigation')[0]?.responseStatus || null") ?? response?.Status;
        }
        catch (PlaywrightException)
        {
            return response?.Status;
        }
    }
}