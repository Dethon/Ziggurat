using System.Linq.Expressions;
using Accounts.Store;
using Domain.DTOs.Channel;
using Domain.Security;

namespace Accounts.Sessions;

// Whether the chat is open to a person (user's decisions, 2026-12-04): once an owner turned it on for
// them, and always for an owner or the operator, whose admin area is in the chat client — an owner with
// it off could not reach the page that turns it back on. Off, every channel of a chat client is refused
// them: the chat client's pages, hub, uploads and dictation (signalr), the hub's listing of their apps
// (persons-apps), SexyTime (sexytime) and Telegram (telegram), which close with WebChat. Voice is the
// household's, not a chat, and Sugary, the admin API and the rest are not the chat's: they let them in.
public static class WebChatAccess
{
    private static readonly HashSet<string> _chatChannels =
        [ChannelIds.SignalR, AppChannels.PersonsApps, AppChannels.SexyTime, ChannelIds.Telegram];

    // For a query: TelegramLinks.TelegramIdOfAsync offers no question to a Telegram that is off.
    public static readonly Expression<Func<User, bool>> On = u => u.UsesWebChat || u.Role == Role.Owner || u.IsOperator;

    private static readonly Func<User, bool> _isOn = On.Compile();

    public static bool IsOn(User user) => _isOn(user);

    public static bool Guards(string channel) => _chatChannels.Contains(channel);

    // What a channel lets in: anyone on one that is not the chat's.
    public static bool Admits(SessionIdentity identity, string channel) => identity.UsesWebChat || !Guards(channel);
}