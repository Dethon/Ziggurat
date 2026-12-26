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
        var spaces = await topics.GetSpacesAsync();
        if (spaces is { IsLive: true, Value: { } household }
            && (household.FirstOrDefault(s => s.Slug == page.State.CurrentSlug) ?? household.FirstOrDefault()) is { } space)
        {
            await topics.JoinSpaceAsync(space.Slug);
            var rejoined = page.State.Named && page.State.CurrentSlug == space.Slug;
            dispatcher.Dispatch(new SpaceValidated(space.Slug, space.Name, space.AccentColor, space.DefaultAgent, rejoined));
        }
    }
}