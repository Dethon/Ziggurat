using Domain.Contracts;
using Domain.DTOs.Channel;
using Domain.Tools.HomeAssistant.Vfs;

namespace Tests.Unit.Domain.HomeAssistant.Vfs;

// The home's watches as one caller reaches them, over a home of the test's.
internal static class HaWatchMount
{
    public static HaWatchFileSystem Over(
        Func<IHomeAssistantClient> client, TimeProvider? time = null, ConversationContext? caller = null,
        HaWatches? watches = null, ISatelliteCatalog? satellites = null) =>
        (HaWatchFileSystem)new HaWatchFileSystem(new HaWatchKeeper(
                watches ?? new HaWatches(client, time), new HaCatalogProvider(client, time), satellites))
            .For(new FileSystemCaller(caller, null));
}