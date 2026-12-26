using Domain.Contracts;

namespace Infrastructure.Clients.Browser;

// What became of a tab while a call had it, and what stands on it. Three facts that no one of them gives the
// others: a form posted to its own address is a new document under one url, pushState moves the url under one
// document, and only a new document takes the refs with it (web-browsing.md).
internal sealed record Landing(string From, string At, bool? Replaced)
{
    // Another document stands where the call began. Only what was marked, or loaded, can be told to be.
    public bool NewDocument => Replaced is true;

    public bool AddressMoved => At != From;

    // An unmarked page gives no sign but its address.
    public bool RefsDied => Replaced ?? AddressMoved;

    // Another page to whoever reads it: a fragment is a place on the same one.
    public bool Navigated => NewDocument || WithoutFragment(At) != WithoutFragment(From);

    // The page it was sent to had not answered when the wait for it ran out: what stands is what it was sent from.
    public bool Stalled { get; init; }

    // The check standing in the page's place, and what the server answered: of the document, so a call that left
    // the one it found standing has neither to tell.
    public BotWall? Wall { get; init; }

    public int? HttpStatus { get; init; }

    public static string WithoutFragment(string url) => url.Split('#', 2)[0];
}