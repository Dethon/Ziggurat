using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.Mail;

// A folder of fifty thousand messages, copied once through the server's own client and asked what a person asks.
public sealed class MailScaleTests(MailScaleTests.Big big) : IClassFixture<MailScaleTests.Big>
{
    private const int Messages = 50_000;
    private const string Inbox = "/outlook/folders/Bandeja de entrada";

    [Fact]
    public async Task AListing_HoldsTheNewestTwoHundred_AndSaysHowManyThereAre()
    {
        var asked = big.Server.Graph.Asked.Count;

        var answer = await big.Server.GlobAsync(Inbox, "*");

        var entries = answer["entries"]!.AsArray().Select(entry => entry!.GetValue<string>()).ToList();
        entries.Count.ShouldBe(200);
        entries.ShouldBe(entries.OrderDescending(StringComparer.Ordinal));
        entries[0].ShouldContain("/2026-12-31T1300 ");
        answer["truncated"]!.GetValue<bool>().ShouldBeTrue();
        answer["total"]!.GetValue<int>().ShouldBe(Messages);
        answer["note"]!.GetValue<string>().ShouldContain("query");
        big.Server.Graph.Asked.Count.ShouldBe(asked);
    }

    [Fact]
    public async Task ADate_NarrowsIt()
    {
        var day = await big.Server.GlobAsync(Inbox, "2026-12-30*");

        day["total"]!.GetValue<int>().ShouldBe(144);
        day["entries"]!.AsArray().ShouldAllBe(entry => entry!.GetValue<string>().StartsWith($"{Inbox}/2026-12-30T"));
        day["note"].ShouldBeNull();
    }

    // The engine stops a statement at ten seconds, reading the index into it included.
    [Fact]
    public async Task WhoFillsIt_IsOneStatement()
    {
        var rows = await big.Server.RowsAsync(
            "select from_address, count(*) from messages group by 1 order by 2 desc, 1 limit 3");

        rows.ShouldBe(["sender0@example.org | 500", "sender10@example.org | 500", "sender11@example.org | 500"]);
    }

    // The file a script opens, by the path the listing gives it.
    [Fact]
    public async Task TheTablesFile_NamesEveryMessagesPath()
    {
        var bytes = await big.Server.BytesAsync("/outlook/messages.parquet");

        var paths = (await ParquetRows.OfAsync(bytes, "path")).Select(row => row[0]!).ToList();

        paths.Count.ShouldBe(Messages);
        paths.Distinct().Count().ShouldBe(Messages);
        paths.ShouldAllBe(path => path.StartsWith($"/mail{Inbox}/20"));
    }

    public sealed class Big : IAsyncLifetime
    {
        public MailServer Server { get; private set; } = null!;

        public async Task InitializeAsync()
        {
            // As it is once copied, however long these tests take.
            Server = await MailServer.StartAsync(settings => settings with
            {
                Upkeep = settings.Upkeep with { AskedAge = TimeSpan.FromHours(1) }
            });
            var mailbox = Server.Links.Link(MailServer.Ana).Mailbox;
            var newest = new DateTimeOffset(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);
            foreach (var i in Enumerable.Range(0, Messages))
            {
                mailbox.Receive($"message {i}", newest.AddMinutes(-10 * i), from: $"Sender {i % 100} <sender{i % 100}@example.org>");
            }

            await Server.CopyAsync();
        }

        public Task DisposeAsync() => Server.DisposeAsync().AsTask();
    }
}