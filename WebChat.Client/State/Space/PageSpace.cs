using WebChat.Client.Contracts;

namespace WebChat.Client.State.Space;

// The space this page is in, joined on the hub: the one it shows when the household has it, else the
// household's first. A page's first load and every connection that comes back join it the same way, since
// a connection renewed while the page still loaded came back before the page knew its space, and joining
// the placeholder slug it still showed left it in none (the hub refuses a slug the household has no space by).
public static class PageSpace
{
    public static async Task JoinAsync(ITopicService topics, SpaceStore page, IDispatcher dispatcher)
    {
        // The space the page was last named is nearly always still the one it is in, so it is joined without
        // waiting for the list to say so. A household it has since left refuses that, which nobody hears of:
        // the list names the space to join instead.
        var asking = topics.GetSpacesAsync();
        var named = page.State.Named ? page.State.CurrentSlug : null;
        var joining = named is null ? null : topics.JoinSpaceAsync(named);
        var spaces = await asking;
        if (spaces is { IsLive: true, Value: { } household }
            && (household.FirstOrDefault(s => s.Slug == page.State.CurrentSlug) ?? household.FirstOrDefault()) is { } space)
        {
            await (joining is not null && space.Slug == named ? joining : topics.JoinSpaceAsync(space.Slug));
            var rejoined = page.State.Named && page.State.CurrentSlug == space.Slug;
            dispatcher.Dispatch(new SpaceValidated(space.Slug, space.Name, space.AccentColor, space.DefaultAgent, rejoined));
        }
    }
}