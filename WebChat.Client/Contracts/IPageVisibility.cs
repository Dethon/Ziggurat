namespace WebChat.Client.Contracts;

// Whether the page is where nobody is looking: a tab behind another, a window minimised, a phone's app
// behind another. Asked of the browser each time, never kept from what it last announced: an announcement
// missed (a phone resumes in more ways than one) would leave a page reading nothing for good.
public interface IPageVisibility
{
    ValueTask<bool> IsHiddenAsync();
}