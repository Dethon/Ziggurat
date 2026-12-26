using System.Reflection;
using Domain.Contracts;
using Domain.DTOs.Channel;
using Domain.DTOs.FileSystem;
using Domain.Tools.HomeAssistant.Vfs;
using Domain.Tools.Sugary.Watches;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Shouldly;
using Tests.Unit.Domain.HomeAssistant.Vfs;

namespace Tests.Unit.Domain.Tools.Watches;

// The registrar asks a mount for itself as one caller sees it, once per call, and that view is the instance that
// answers — so whatever the server built the mount with, the view must have too. The failure this pins is silent:
// a dependency the view lost leaves the server's one instance working and the one that answers calls not, with
// nothing at compile time to say so. Asked of every instance field, the ones it inherits too, so a dependency
// added tomorrow is covered without naming it.
public class WatchFileSystemCallerViewTests
{
    private static readonly Account _her = new("household-home", "user-her");

    private static readonly FileSystemCaller _jonas = new(
        new ConversationContext("jonas", "conv-1", _her.UserId, new ReplyTarget("telegram", "conv-1"),
            Principal: new Principal("telegram", _her.UserId, _her)),
        null, "a-delegation", Mock.Of<ICallHousehold>());

    private static readonly FakeHaClient _home = new();

    public static TheoryData<FileSystemBackendBase> Mounts() => new(
        new HaWatchFileSystem(new HaWatchKeeper(
            new HaWatches(() => _home, new FakeTimeProvider()), new HaCatalogProvider(() => _home, new FakeTimeProvider()), Mock.Of<ISatelliteCatalog>())),
        new SugaryWatchFileSystem(new SugaryWatchKeeper(
            Mock.Of<IGlucoseWatches>(), Mock.Of<IHouseholdVoices>(), TimeZoneInfo.Utc, new FakeTimeProvider())));

    [Theory]
    [MemberData(nameof(Mounts), DisableDiscoveryEnumeration = true)]
    public void AView_DiffersFromItsMount_InTheCallerAndNothingElse(FileSystemBackendBase mount)
    {
        var view = mount.For(_jonas);

        view.ShouldBeOfType(mount.GetType());
        var fields = FieldsOf(mount.GetType()).ToList();
        var differing = fields.Where(f => !Equals(f.GetValue(mount), f.GetValue(view))).ToList();

        differing.Select(f => f.GetValue(view)).ShouldBe([_jonas]);
        // A lost dependency would compare null to null and pass, so the mounts above have to set every one.
        fields.Where(f => f.GetValue(mount) is null).Select(f => f.Name).ShouldBeEmpty();
        differing.Single().GetValue(mount).ShouldBe(FileSystemCaller.Nobody);
    }

    // The mount and the keeper behind it are one instance for every caller, so nothing of a call may stay on
    // either: two views taken before either writes are each still their own caller's.
    [Fact]
    public async Task TwoCallersOfOneMount_AreNeverEachOther()
    {
        var home = new FakeHaClient();
        var mount = new HaWatchFileSystem(new HaWatchKeeper(
            new HaWatches(() => home, new FakeTimeProvider()), new HaCatalogProvider(() => home, new FakeTimeProvider())));
        var jonas = mount.For(_jonas);
        var jack = mount.For(new FileSystemCaller(
            new ConversationContext("jack", "conv-2", "fran", new ReplyTarget("voice", "conv-2", "kitchen-01")), null, "his-delegation"));

        await WriteAsync(jack, "his");
        await WriteAsync(jonas, "hers");
        (await mount.CreateAsync("nobodys/watch.json", Watch, false, true, CancellationToken.None))
            .ShouldBeOfType<FsResult<FsCreateResult>.Err>().Error.Message.ShouldContain("no conversation context");

        var watches = await new HaWatches(() => home).ListAsync(CancellationToken.None);
        watches.Select(w => (w.Id, w.AgentId, w.UserId, w.DeliverTo!.Single(), w.Meta.Delegation)).ShouldBe(
        [
            ("hers", "jonas", _her.UserId, "telegram", "a-delegation"),
            ("his", "jack", "fran", "voice:kitchen-01", "his-delegation")
        ]);
    }

    private const string Watch = """
        {"name":"Low","triggers":[{"trigger":"state","entity_id":"sensor.x"}],"effects":[{"kind":"prompt","prompt":"Say so"}]}
        """;

    private static async Task WriteAsync(FileSystemBackendBase mount, string id) =>
        (await mount.CreateAsync($"{id}/watch.json", Watch, false, true, CancellationToken.None))
            .ShouldBeOfType<FsResult<FsCreateResult>.Ok>();

    private static IEnumerable<FieldInfo> FieldsOf(Type? type) => type is null
        ? []
        : type.GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly)
            .Concat(FieldsOf(type.BaseType));
}