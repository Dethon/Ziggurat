using Microsoft.JSInterop;
using WebChat.Client.Helpers;
using WebChat.Client.State;
using WebChat.Client.State.Composer;
using WebChat.Client.State.Topics;

namespace WebChat.Client.Services;

// What the side chat's panel and the button beside selected words both do.
public sealed class SideChatPage(IDispatcher dispatcher, IJSRuntime js)
{
    public void AddToChat(string mainTopicId, string words)
    {
        dispatcher.Dispatch(new OfferComposerText(mainTopicId, SideChatWords.ForMainChat(words), TextPlacement.Below));

        // Where the side chat covers the main one, the words would land out of sight.
        if (((IJSInProcessRuntime)js).Invoke<bool>("sideChat.coversTheChat"))
        {
            dispatcher.Dispatch(new CloseSideChat(mainTopicId));
        }
    }
}