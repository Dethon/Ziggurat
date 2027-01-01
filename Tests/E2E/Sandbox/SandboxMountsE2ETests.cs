using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Domain.Channels;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.FileSystem;
using Domain.DTOs.Sugary;
using Domain.Security;
using Domain.Tools.Files;
using Domain.Tools.FileSystem.Bridge;
using Domain.Tools.Mail.Reading;
using Domain.Tools.Mail.Rules;
using Domain.Tools.Mail.Vfs;
using Domain.Tools.Sugary.Vfs;
using Domain.Tools.Web.Vfs;
using Infrastructure.Clients;
using Infrastructure.HtmlProcessing;
using Infrastructure.Utils;
using Mcp.Hosting;
using Mcp.Tables;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Moq;
using Shouldly;
using Tests.E2E.Fixtures;
using Tests.Integration.Fixtures;
using Tests.Integration.McpServers;
using Tests.Unit.Domain.Sugary;
using Tests.Unit.Domain.Tools.FileSystem.Bridge;
using Tests.Unit.Domain.Tools.Mail;

namespace Tests.E2E.Sandbox;

// Every mount of the calling session is a filesystem to the shell: the real image, its launcher
// and its FUSE daemon, against the agent's bridge endpoint hosted by the fixture over an in-memory
// registry. A test mints a call the way the exec tool does and hands its token over on `_meta`.
[Trait("Category", "E2E")]
[Collection(SandboxE2ECollection.Name)]
public class SandboxMountsE2ETests(SandboxE2EFixture fixture)
{
    private static (MemoryDisk Vault, RenderedMount Timers) Mounts() => (
        new MemoryDisk("vault", new Dictionary<string, string>
        {
            ["notes/todo.md"] = "- [ ] TODO buy milk\n",
            ["notes/deep/more.md"] = "another TODO here\n",
            ["inbox.md"] = "nothing to see\n"
        }),
        new RenderedMount("timers", new Dictionary<string, string>
        {
            ["eggs/status.json"] = """{"label":"eggs","remainingSeconds":120}""",
            ["tea/status.json"] = """{"label":"tea","remainingSeconds":30}"""
        }));

    private VfsCall Mint(params (global::Domain.Contracts.FileSystemBackendBase Backend, string MountPoint, ShellReach? Reach)[] extra)
    {
        var (vault, timers) = Mounts();
        var registry = BridgeFixtures.Registry(
            [(vault, "/vault", null), (timers, "/timers", null), .. extra]);
        return fixture.Bridge.Mint(registry, BridgeFixtures.Everything, null, null);
    }

    // The daemon answers every file operation and action a command makes, so it is the root
    // process a command can reach most of; it mounts as root and then keeps nothing, in every
    // thread — the bounding set and no-new-privs are per thread, and a thread that kept them could
    // still exec a setuid-root binary back to root. The unit unmounts once it is done.
    [SkippableFact]
    public async Task TheDaemonServingACommand_HoldsNoPrivilegeOnceMounted()
    {
        Skip.IfNot(fixture.Available, "Docker is not available");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var client = await fixture.ConnectAsync(cts.Token);

        var result = await ExecAsync(client, """
            cat /vault/inbox.md >/dev/null
            pid=$(pgrep -x vfs-daemon | head -1)
            [ -n "$pid" ] || { echo "no daemon"; exit 2; }
            for task in /proc/$pid/task/*; do grep -E '^(Uid|CapEff|CapBnd|NoNewPrivs)' $task/status; done
            """, Mint(), cts.Token);

        var stdout = Stdout(result);
        stdout.ShouldNotContain("no daemon");
        stdout.ShouldContain("Uid:");
        stdout.ShouldNotMatch(@"Uid:\s+0\s");
        stdout.ShouldNotMatch(@"CapEff:\s+0*[1-9a-f]");
        stdout.ShouldNotMatch(@"CapBnd:\s+0*[1-9a-f]");
        stdout.ShouldNotMatch(@"NoNewPrivs:\s+0");
    }

    // A mount is a link into /vfs, and find does not follow a link it starts from unless asked; a
    // login shell asks for it, so `find /vault` walks the vault as it would a directory.
    [SkippableFact]
    public async Task FindFromAMountsPath_WalksTheMount()
    {
        Skip.IfNot(fixture.Available, "Docker is not available");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var client = await fixture.ConnectAsync(cts.Token);
        var call = Mint();

        var result = await ExecAsync(client, "find /vault -name '*.md' | sort", call, cts.Token);

        Stdout(result).ShouldBe(
            "/vault/inbox.md\n/vault/notes/deep/more.md\n/vault/notes/todo.md\n", result.ToString());
    }

    // A rendered file has no size the mount can give; served with direct I/O it is read in full.
    [SkippableFact]
    public async Task JqOnARenderedStatusFile_ReadsItWhole()
    {
        Skip.IfNot(fixture.Available, "Docker is not available");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var client = await fixture.ConnectAsync(cts.Token);
        var call = Mint();

        var result = await ExecAsync(client,
            "jq -r .remainingSeconds /timers/eggs/status.json; wc -c < /timers/tea/status.json; python3 -c \"print(open('/timers/tea/status.json').read())\"",
            call, cts.Token);

        Stdout(result).ShouldBe("120\n37\n{\"label\":\"tea\",\"remainingSeconds\":30}\n", result.ToString());
    }

    // Her log's tables are Parquet a command reads with what the image carries: Polars and DuckDB,
    // the CLI at the version the Sugary server queries with. A reader of Parquet seeks to the footer
    // at the end of the file, so this is what proves the mount's sizes and the bridge's bytes agree.
    [SkippableFact]
    public async Task HerTables_AreReadByPolarsAndDuckDb()
    {
        Skip.IfNot(fixture.Available, "Docker is not available");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var client = await fixture.ConnectAsync(cts.Token);
        var log = new InMemorySugaryLog();
        log.Meals.AddRange(
        [
            new LoggedMeal(Guid.NewGuid(), DateTimeOffset.Parse("2026-08-09T12:30:00Z"), new CarbRange(42, 70, 112), null,
                MealOutcome.High, null,
                [new LoggedItem(0, "paella", null, null, null, new CarbRange(42, 70, 112), ItemSource.Estimate, null, false, null)]),
            new LoggedMeal(Guid.NewGuid(), DateTimeOffset.Parse("2026-08-10T07:00:00Z"), new CarbRange(20, 30, 40), null,
                MealOutcome.InRange, null,
                [new LoggedItem(0, "toast", null, null, null, new CarbRange(20, 30, 40), ItemSource.Label, null, false, null)])
        ]);
        log.Glucose.AddRange(
        [
            new LoggedGlucose(DateTimeOffset.Parse("2026-08-09T12:30:00Z"), 110, GlucoseTrend.Steady, GlucoseSource.Current),
            new LoggedGlucose(DateTimeOffset.Parse("2026-08-09T13:30:00Z"), 190, GlucoseTrend.Unknown, GlucoseSource.Graph)
        ]);
        var sugary = new SugaryFileSystem(log, TimeZoneInfo.FindSystemTimeZoneById("Europe/Madrid"), new DuckDbTableEngine(), new ReadSnapshots(TimeProvider.System))
            .For(InMemorySugaryLog.Her);
        var call = Mint((sugary, "/sugary", null));

        var result = await ExecAsync(client,
            "python3 -c \"import polars as pl; print(pl.read_parquet('/sugary/meals/2026-08.parquet')['carbs_g'].sum())\"; "
            + "duckdb -noheader -csv -c \"select string_agg(items, ' then ' order by eaten_at) from '/sugary/meals/*.parquet'\"; "
            + "python3 -c \"import duckdb; print(duckdb.sql('select count(*) from read_parquet(\\'/sugary/items/*.parquet\\')').fetchall()[0][0])\"; "
            + "duckdb -noheader -csv -c \"select max(mg_dl) from '/sugary/glucose/*.parquet'\"; "
            + "duckdb --version | cut -d' ' -f1",
            call, cts.Token);

        Stdout(result).ShouldBe("100.0\npaella then toast\n2\n190.0\nv2.0.1\n", result.ToString());
    }

    // A mailbox of fifty thousand messages: the whole index is one table a script reads, whose paths the mount opens.
    // Listed as a directory it is the newest 200, as everywhere.
    [SkippableFact]
    public async Task AMailboxsTable_NamesEveryMessagesPath_ToACommand()
    {
        Skip.IfNot(fixture.Available, "Docker is not available");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        await using var client = await fixture.ConnectAsync(cts.Token);
        const int messages = 50_000;
        var newest = DateTimeOffset.Parse("2026-12-31T12:00:00Z");
        var index = new InMemoryMailIndex(messages, newest);
        var mail = new MailFileSystem(
                index, new NoMailUpkeep(), new MailReader(index, new InMemoryMailbox(), new MailHtml(), TimeProvider.System), Mock.Of<IMailFiling>(),
                new InMemoryDrafts(newest), new MailRuleBook(new InMemoryMailbox(), TimeProvider.System), new NoContacts(), new ArrivingFiles(beside: null, TimeProvider.System), TimeZoneInfo.FindSystemTimeZoneById("Europe/Madrid"),
                new DuckDbTableEngine(), new ReadSnapshots(TimeProvider.System))
            .For(new FileSystemCaller(MailServer.TurnOf(MailServer.Ana), Bridge: null));
        var call = Mint((mail, "/mail", null));

        var result = await ExecAsync(client,
            "ls /mail /mail/outlook; ls /mail/outlook/folders/Inbox | wc -l; "
            + "duckdb -noheader -csv -c \"select count(distinct path) from '/mail/outlook/messages.parquet'\"; "
            + "duckdb -noheader -list -c \"select path from '/mail/outlook/messages.parquet' order by received limit 1\" "
            + "| while read -r oldest; do stat -c '%F' \"$oldest\"; ls \"$oldest\"; grep -c 'text of m-50000' \"$oldest/message.md\"; done",
            call, cts.Token);

        Stdout(result).ShouldBe(
            "/mail:\nREADME.md\noutlook\n\n/mail/outlook:\ndrafts\nfolders\nmark\nmessages.parquet\noperations\nundo\n200\n50000\ndirectory\n"
            + "links.md\nmessage.md\nthread.md\n1\n", result.ToString());
    }

    // What came with thirty messages and a spreadsheet, added up where it is. Both formats are read from their end, on a
    // mount that says no size before a file is opened.
    [SkippableFact]
    public async Task WhatCameAttached_IsReadInPlace_ByOneCommand()
    {
        Skip.IfNot(fixture.Available, "Docker is not available");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        await using var client = await fixture.ConnectAsync(cts.Token);
        const int invoices = 30;
        var index = new InMemoryMailIndex(messages: 40, DateTimeOffset.Parse("2026-12-31T12:00:00Z"), withFiles: invoices + 1);
        var mailbox = new InMemoryMailbox(id => int.Parse(id[2..]) switch
        {
            <= invoices and var n => ("factura.pdf", Invoice(total: n)),
            invoices + 1 => ("gastos.xlsx", Spreadsheet(1000, 2000)),
            _ => null
        });
        var mail = new MailFileSystem(
                index, new NoMailUpkeep(), new MailReader(index, mailbox, new MailHtml(), TimeProvider.System), Mock.Of<IMailFiling>(),
                new InMemoryDrafts(TimeProvider.System.GetUtcNow()), new MailRuleBook(mailbox, TimeProvider.System), new NoContacts(), new ArrivingFiles(beside: null, TimeProvider.System), TimeZoneInfo.Utc,
                new DuckDbTableEngine(), new ReadSnapshots(TimeProvider.System))
            .For(new FileSystemCaller(MailServer.TurnOf(MailServer.Ana), Bridge: null));

        var result = await ExecAsync(client,
            """
            duckdb -noheader -list -c "select path from '/mail/outlook/messages.parquet' where has_attachments" | while read -r message; do
              ls "$message/attachments" | grep -q pdf && pdftotext "$message/attachments/factura.pdf" -
            done | awk '/Total/ { sum += $2 } END { print sum }'
            python3 - <<'PY'
            import glob, openpyxl
            for path in glob.glob("/mail/outlook/folders/Inbox/*/attachments/*.xlsx"):
                print(sum(row[0] for row in openpyxl.load_workbook(path).active.iter_rows(values_only=True)))
            PY
            """, Mint((mail, "/mail", null)), cts.Token);

        Stdout(result).ShouldBe($"{invoices * (invoices + 1) / 2}\n3000\n", result.ToString());
    }

    // Filed from a script as by the file tools, and each change it made undone by what the result says of it.
    [SkippableFact]
    public async Task MailFiledByACommand_IsInItsRecord_AndPutBack()
    {
        Skip.IfNot(fixture.Available, "Docker is not available");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        await using var client = await fixture.ConnectAsync(cts.Token);
        await using var server = await MailServer.StartAsync();
        var mailbox = server.Links.Link(MailServer.Ana).Mailbox;
        var noon = DateTimeOffset.Parse("2026-12-31T12:00:00Z");
        var (moved, removed, kept) = (mailbox.Receive("una factura", noon), mailbox.Receive("una oferta", noon.AddHours(-1), files: [new GraphFile("a.pdf", [1])]),
            mailbox.Receive("un saludo", noon.AddHours(-2)));
        var many = Enumerable.Range(3, 5).Select(i => mailbox.Receive($"recibo {i}", noon.AddHours(-i))).ToList();
        await server.CopyAsync();
        var mail = server.Service<MailFileSystem>().For(new FileSystemCaller(MailServer.TurnOf(MailServer.Ana), Bridge: null));
        var call = Mint((mail, "/mail", null));

        var result = await ExecAsync(client,
            """
            cd "/mail/outlook/folders/Bandeja de entrada"
            mv *factura* ../Archivo/ && ls ../Archivo | grep -c factura
            rm -r *oferta*
            cd /mail/outlook
            ./mark --read --where "subject like 'recibo%'" | jq .done
            mkdir -p folders/Recibos/2026
            for recibo in folders/*/*recibo*; do mv "$recibo" folders/Recibos/2026/; done
            rm "$(ls -d folders/*/*saludo*)/message.md" 2>/dev/null
            true
            """, call, cts.Token);

        Stdout(result).ShouldBe("1\n5\n", result.ToString());
        (mailbox.FolderOf(moved), mailbox.FolderOf(removed), mailbox.FolderOf(kept)).ShouldBe(("f-archive", "f-deleted", "f-inbox"));
        mailbox.FolderPaths.ShouldBe(["Recibos", "Recibos/2026"]);
        var receipts = mailbox.Folders.Single(folder => folder.Name == "2026").Id;
        many.ShouldAllBe(id => mailbox.FolderOf(id) == receipts);
        var changes = call.Changes;
        changes.Select(change => (change.Operation, change.Status)).ShouldBe(
            [.. Enumerable.Repeat(("move", "applied"), 1 + many.Count), ("delete", "applied"), ("action", "applied"), ("delete", "refused")],
            ignoreOrder: true, result.ToString());
        // The first into a folder that was not there is undone with the folder made for it.
        changes.Count(change => change.Note?.Contains("was made for it") == true).ShouldBe(1, result.ToString());

        await ExecAsync(client, "cd /mail/outlook; ./undo $(ls -r operations)", Mint((mail, "/mail", null)), cts.Token);

        many.Append(moved).Append(removed).ShouldAllBe(id => mailbox.FolderOf(id) == "f-inbox");
        mailbox.FolderPaths.ShouldAllBe(folder => folder.StartsWith("Elementos eliminados/"));
    }

    // Folders made, renamed, nested and thrown away as a script does it on a disk.
    [SkippableFact]
    public async Task MailFoldersReorganisedByACommand_AreAsItLeftThem()
    {
        Skip.IfNot(fixture.Available, "Docker is not available");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        await using var client = await fixture.ConnectAsync(cts.Token);
        await using var server = await MailServer.StartAsync();
        var mailbox = server.Links.Link(MailServer.Ana).Mailbox;
        var (bills, old) = (mailbox.AddFolder("Facturas"), mailbox.AddFolder("Viejo"));
        var message = mailbox.Receive("recibo", DateTimeOffset.Parse("2026-12-31T12:00:00Z"), folder: bills);
        mailbox.Receive("otro", DateTimeOffset.Parse("2026-12-30T12:00:00Z"), folder: old);
        await server.CopyAsync();
        var mail = server.Service<MailFileSystem>().For(new FileSystemCaller(MailServer.TurnOf(MailServer.Ana), Bridge: null));
        var call = Mint((mail, "/mail", null));

        var result = await ExecAsync(client,
            """
            cd /mail/outlook
            cd folders
            mkdir -p Casa/2026 "Por pagar/Luz"
            mv Facturas Casa/2026/ && mv Casa/2026/Facturas Casa/2026/Recibos
            ls Casa/2026/Recibos | grep -c recibo
            rm -r Viejo
            ls
            rm -r Archivo
            """, call, cts.Token);

        Stdout(result).ShouldBe(
            "1\nArchivo\nBandeja de entrada\nBorradores\nCasa\nCorreo no deseado\nElementos eliminados\nElementos enviados\nPor pagar\n",
            result.ToString());
        mailbox.FolderPaths.ShouldBe(["Casa", "Casa/2026", "Casa/2026/Recibos", "Elementos eliminados/Viejo", "Por pagar", "Por pagar/Luz"]);
        mailbox.FolderOf(message).ShouldBe(bills);
        call.Changes.Count(change => change.Note?.Contains("./undo ") == true).ShouldBe(4, result.ToString());
        // A removal is made once the command ends, so what is refused is said in its record alone.
        call.Changes.Single(change => change.Status == "refused").Error!.ToJsonString().ShouldContain("own folders");
    }

    // A draft written, changed and given its files as a script does it to files on a disk.
    [SkippableFact]
    public async Task ADraftWrittenByACommand_IsAsItLeftIt_WithItsFiles()
    {
        Skip.IfNot(fixture.Available, "Docker is not available");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        await using var client = await fixture.ConnectAsync(cts.Token);
        await using var server = await MailServer.StartAsync();
        var mailbox = server.Links.Link(MailServer.Ana).Mailbox;
        var asked = mailbox.Receive("Cita", DateTimeOffset.Parse("2026-12-31T12:00:00Z"), html: "<p>¿El jueves?</p>", files: [new GraphFile("plano.pdf", [1, 2, 3])]);
        await server.CopyAsync();
        var mail = server.Service<MailFileSystem>().For(new FileSystemCaller(MailServer.TurnOf(MailServer.Ana), Bridge: null));
        var call = Mint((mail, "/mail", null));
        var result = await ExecAsync(client,
            """
            cd /mail/outlook
            cita=$(ls -d folders/*/*Cita*)
            mkdir -p "drafts/El jueves/attachments"
            printf -- '---\nreply_to: %s\n---\n\nEl **jueves** a las 9.\n' "$(basename "$cita")" > "drafts/El jueves/draft.md"
            head -c 5000000 /dev/zero > /tmp/grande.bin
            cp /tmp/grande.bin "$cita/attachments/plano.pdf" "drafts/El jueves/attachments/"
            sed -i 's/a las 9/a las 10/' "drafts/El jueves/draft.md"
            ls -R drafts
            tail -1 "drafts/El jueves/draft.md"
            """, Mint((mail, "/mail", null)), cts.Token);

        Stdout(result).ShouldBe(
            "drafts:\nEl jueves\n\ndrafts/El jueves:\nattachments\ndraft.md\n\ndrafts/El jueves/attachments:\ngrande.bin\nplano.pdf\n"
            + "El **jueves** a las 10.\n", result.ToString());
        var draft = mailbox.Drafts.ShouldHaveSingleItem();
        draft.ShouldNotBe(asked);
        var (to, _, _, subject, html) = mailbox.Shown(draft);
        (to, subject).ShouldBe(("Facturas@iberdrola.example", "Re: Cita"));
        html.ShouldContain("<strong>jueves</strong> a las 10.");
        html.ShouldContain("¿El jueves?");
        mailbox.FilesOf(draft).Select(file => (file.Name, file.Bytes!.Length)).ShouldBe([("grande.bin", 5_000_000), ("plano.pdf", 3)], ignoreOrder: true);

        // The next command finds it as it is in Outlook, and what a shell closes without a look is refused in its record.
        var changed = await ExecAsync(client,
            """
            cd "/mail/outlook/drafts/El jueves"
            sed -i 's/a las 10/a las 11/' draft.md && rm attachments/plano.pdf
            printf -- '---\nto: nadie\n---\nx\n' > draft.md
            mkdir -p ../otro && echo x > ../otro/suelto.txt
            """, call, cts.Token);

        mailbox.Drafts.ShouldBe([draft]);
        mailbox.Shown(draft).Html.ShouldContain("<strong>jueves</strong> a las 11.");
        mailbox.FilesOf(draft).ShouldHaveSingleItem().Name.ShouldBe("grande.bin");
        var refused = call.Changes.Where(change => change.Status == "refused").Select(change => $"{change.Error!["message"]}").ToList();
        refused.Count.ShouldBe(2, changed.ToString());
        refused.ShouldContain(message => message.StartsWith("'nadie' in to is no address"));
        refused.ShouldContain(message => message.Contains("a draft is a directory", StringComparison.OrdinalIgnoreCase));
    }

    private static byte[] Invoice(int total)
    {
        var text = $"BT /F1 12 Tf 20 100 Td (Total: {total}) Tj ET";
        return Encoding.ASCII.GetBytes(
            $"""
             %PDF-1.4
             1 0 obj <</Type /Catalog /Pages 2 0 R>> endobj
             2 0 obj <</Type /Pages /Kids [3 0 R] /Count 1>> endobj
             3 0 obj <</Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] /Contents 4 0 R /Resources <</Font <</F1 5 0 R>>>>>> endobj
             4 0 obj <</Length {text.Length}>> stream
             {text}
             endstream endobj
             5 0 obj <</Type /Font /Subtype /Type1 /BaseFont /Helvetica>> endobj
             trailer <</Root 1 0 R /Size 6>>
             %%EOF
             """);
    }

    private static byte[] Spreadsheet(params int[] cells)
    {
        const string relations = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        const string main = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        const string package = "http://schemas.openxmlformats.org/package/2006";
        const string kind = "application/vnd.openxmlformats-officedocument.spreadsheetml";
        var parts = new (string Name, string Xml)[]
        {
            ("[Content_Types].xml",
                $"<Types xmlns='{package}/content-types'><Default Extension='rels' ContentType='application/vnd.openxmlformats-package.relationships+xml'/>"
                + $"<Override PartName='/xl/workbook.xml' ContentType='{kind}.sheet.main+xml'/>"
                + $"<Override PartName='/xl/worksheets/sheet1.xml' ContentType='{kind}.worksheet+xml'/></Types>"),
            ("_rels/.rels",
                $"<Relationships xmlns='{package}/relationships'><Relationship Id='r1' Type='{relations}/officeDocument' Target='xl/workbook.xml'/></Relationships>"),
            ("xl/workbook.xml",
                $"<workbook xmlns='{main}' xmlns:r='{relations}'><sheets><sheet name='s' sheetId='1' r:id='r1'/></sheets></workbook>"),
            ("xl/_rels/workbook.xml.rels",
                $"<Relationships xmlns='{package}/relationships'><Relationship Id='r1' Type='{relations}/worksheet' Target='worksheets/sheet1.xml'/></Relationships>"),
            ("xl/worksheets/sheet1.xml",
                $"<worksheet xmlns='{main}'><sheetData>{string.Concat(cells.Select(cell => $"<row><c><v>{cell}</v></c></row>"))}</sheetData></worksheet>")
        };
        using var held = new MemoryStream();
        using (var zip = new ZipArchive(held, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, xml) in parts)
            {
                using var part = new StreamWriter(zip.CreateEntry(name).Open());
                part.Write(xml);
            }
        }

        return held.ToArray();
    }

    [SkippableFact]
    public async Task LsOfARenderedDirectory_ListsWhatGlobLists()
    {
        Skip.IfNot(fixture.Available, "Docker is not available");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var client = await fixture.ConnectAsync(cts.Token);
        var call = Mint();

        var result = await ExecAsync(client, "ls /timers; ls -d /timers/*/", call, cts.Token);

        Stdout(result).ShouldBe("eggs\ntea\n/timers/eggs/\n/timers/tea/\n", result.ToString());
    }

    // The browser's files, held the way a session holds them: the web server's own mount, discovered over the
    // wire. A command reads what a page handed over and leaves there what a page is to be given, in the
    // directory the browser acts on for the conversation the command serves, and sees nobody else's.
    [SkippableFact]
    public async Task TheBrowsersFiles_AreReadAndWrittenByACommand_AsItsOwnConversations()
    {
        Skip.IfNot(fixture.Available, "Docker is not available");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var client = await fixture.ConnectAsync(cts.Token);
        var root = Directory.CreateTempSubdirectory("web-files-").FullName;
        try
        {
            var areas = new WebFileAreas(root, 1024 * 1024);
            var mine = areas.For(ConversationScope.Build("jonas", "conv-1"));
            byte[] report = [0x25, 0x50, 0x44, 0x46, 0x00, 0xFF, 0x0A];
            await File.WriteAllBytesAsync(mine.PathFor("report.pdf"), report, cts.Token);
            await File.WriteAllTextAsync(areas.For(ConversationScope.Build("jonas", "conv-2")).PathFor("theirs.txt"), "x", cts.Token);
            await using var web = await InMemoryMcpServer.StartAsync(services =>
            {
                services.AddSingleton(new WebFilesFileSystem(areas, new LocalFileSystemClient(), Arriving.Aside));
                services.AddToolServer(new WebSettings("websearch"))
                    .AddFileSystemTools<WebFilesFileSystem>()
                    .AddFileSystemResource<WebFilesFileSystem>();
            });
            var registry = BridgeFixtures.Registry((Mounts().Vault, "/vault", null));
            await Discovery.MountAsync(registry, web.Client);
            var call = fixture.Bridge.Mint(registry, BridgeFixtures.Everything, null,
                new ConversationContext("jonas", "conv-1", "fran", new ReplyTarget("telegram", "conv-1")));

            var result = await ExecAsync(client,
                "ls /web; od -An -v -tx1 /web/report.pdf | tr -d ' '; cp /vault/inbox.md /web/note.md; "
                + "printf '\\x89PNG\\x00\\x01' > /web/shot.png; mkdir -p /web/out && cp /web/report.pdf /web/out/copy.pdf; "
                + "mv /web/note.md /web/renamed.md; cat /web/renamed.md; rm /web/report.pdf; ls /web",
                call, cts.Token);

            Stdout(result).ShouldBe(
                "report.pdf\n2550444600ff0a\nnothing to see\nout\nrenamed.md\nshot.png\n", result.ToString());
            var left = Directory.EnumerateFiles(mine.Directory, "*", SearchOption.AllDirectories)
                .ToDictionary(file => Path.GetRelativePath(mine.Directory, file), File.ReadAllBytes);
            left.Keys.ShouldBe(["out/copy.pdf", "renamed.md", "shot.png"], ignoreOrder: true, result.ToString());
            left["out/copy.pdf"].ShouldBe(report);
            left["shot.png"].ShouldBe([0x89, 0x50, 0x4E, 0x47, 0x00, 0x01]);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private sealed record WebSettings(string Name) : IMcpHostSettings
    {
        public McpGateSettings Mcp => McpTestSecret.Gate;
    }

    // An outpost is somebody's own computer, and the sandbox's own disk is the shell's already.
    [SkippableFact]
    public async Task NeitherAnOutpostNorTheSandbox_IsServed()
    {
        Skip.IfNot(fixture.Available, "Docker is not available");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var client = await fixture.ConnectAsync(cts.Token);
        var call = Mint(
            (new MemoryDisk("laptop", new Dictionary<string, string> { ["secret.txt"] = "mine" }), "outpost:laptop", null),
            (new MemoryDisk("sandbox", new Dictionary<string, string> { ["x"] = "y" }), "/sandbox", ShellReach.Contained));

        var result = await ExecAsync(client, "ls /vfs; ls /laptop 2>&1 | head -1", call, cts.Token);

        var stdout = Stdout(result);
        stdout.ShouldStartWith("timers\nvault\n", customMessage: result.ToString());
        stdout.ShouldContain("No such file or directory");
    }

    // A name the image already uses keeps the image's directory; the mount is still reachable at
    // /vfs/<name>.
    [SkippableFact]
    public async Task AMountNamedLikeAnImageDirectory_IsServedOnlyUnderVfs()
    {
        Skip.IfNot(fixture.Available, "Docker is not available");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var client = await fixture.ConnectAsync(cts.Token);
        var call = Mint((new MemoryDisk("etc", new Dictionary<string, string> { ["mine.txt"] = "served\n" }), "/etc", null));

        var result = await ExecAsync(client, "cat /vfs/etc/mine.txt; test -f /etc/os-release && echo image", call, cts.Token);

        Stdout(result).ShouldBe("served\nimage\n", result.ToString());
    }

    // The token is the daemon's alone: it reaches the launcher over its socket and the daemon over
    // a pipe, never the command's environment, argv or a file the command can read.
    [SkippableFact]
    public async Task TheToken_NeverReachesAnythingTheCommandCanRead()
    {
        Skip.IfNot(fixture.Available, "Docker is not available");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var client = await fixture.ConnectAsync(cts.Token);
        var call = Mint();

        // Searched for hex-encoded, so the command's own command line — which /proc also shows —
        // never holds the token it is looking for.
        var hex = Convert.ToHexString(System.Text.Encoding.ASCII.GetBytes(call.Token)).ToLowerInvariant();

        var result = await ExecAsync(client, $"""
            ls /vault >/dev/null
            env | od -An -tx1 | tr -d ' \n' | grep -c {hex}
            cat /proc/*/cmdline /proc/*/environ 2>/dev/null | od -An -tx1 | tr -d ' \n' | grep -c {hex}
            find /run /tmp /home -type f -readable -print0 2>/dev/null | xargs -0 cat 2>/dev/null | od -An -tx1 | tr -d ' \n' | grep -c {hex}
            """, call, cts.Token);

        Stdout(result).ShouldBe("0\n0\n0\n", result.ToString());
    }

    // Each exec has its own namespace and its own daemon: two sessions running at once each see
    // their own mounts.
    [SkippableFact]
    public async Task ConcurrentExecsFromTwoSessions_EachSeeTheirOwnMounts()
    {
        Skip.IfNot(fixture.Available, "Docker is not available");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var client = await fixture.ConnectAsync(cts.Token);
        var first = fixture.Bridge.Mint(BridgeFixtures.Registry(
            (new MemoryDisk("vault", new Dictionary<string, string> { ["who.txt"] = "first\n" }), "/vault", null)), BridgeFixtures.Everything, null, null);
        var second = fixture.Bridge.Mint(BridgeFixtures.Registry(
            (new MemoryDisk("vault", new Dictionary<string, string> { ["who.txt"] = "second\n" }), "/vault", null)), BridgeFixtures.Everything, null, null);

        var results = await Task.WhenAll(
            ExecAsync(client, "sleep 1; cat /vault/who.txt", first, cts.Token),
            ExecAsync(client, "sleep 1; cat /vault/who.txt", second, cts.Token));

        Stdout(results[0]).ShouldBe("first\n", results[0].ToString());
        Stdout(results[1]).ShouldBe("second\n", results[1].ToString());
    }

    // One container and one uid: a command of another session can see this one's processes, and
    // /proc/<pid>/root is a way into this exec's namespace, where its mounts are. The mount
    // namespace alone does not keep them apart, so the daemon answers only its own exec's processes.
    [SkippableFact]
    public async Task ACommandOfAnotherSession_CannotReadThisOnesMountsThroughItsProcesses()
    {
        Skip.IfNot(fixture.Available, "Docker is not available");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var client = await fixture.ConnectAsync(cts.Token);
        var owner = fixture.Bridge.Mint(BridgeFixtures.Registry(
            (new MemoryDisk("vault", new Dictionary<string, string> { ["who.txt"] = "the owner's\n" }), "/vault", null)), BridgeFixtures.Everything, null, null);
        var stranger = fixture.Bridge.Mint(BridgeFixtures.Registry(
            (new MemoryDisk("scratch", new Dictionary<string, string> { ["x.txt"] = "x\n" }), "/scratch", null)), BridgeFixtures.Everything, null, null);
        // The bracket keeps the stranger's own command line from matching itself.
        const string reach = "sleep 1; for p in /proc/[0-9]*; do "
                             + "if grep -qa '4\\.3133[7]' $p/cmdline 2>/dev/null; then cat $p/root/vfs/vault/who.txt; ls $p/root/vfs/vault; fi; "
                             + "done 2>&1; echo looked";

        var results = await Task.WhenAll(
            ExecAsync(client, "cat /vault/who.txt; sleep 4.31337", owner, cts.Token),
            ExecAsync(client, reach, stranger, cts.Token));

        Stdout(results[0]).ShouldBe("the owner's\n", results[0].ToString());
        Stdout(results[1]).ShouldEndWith("looked\n", Case.Sensitive, results[1].ToString());
        Stdout(results[1]).ShouldNotContain("the owner's", Case.Sensitive, results[1].ToString());
        Stdout(results[1]).Split('\n').ShouldNotContain("who.txt", results[1].ToString());
        Stdout(results[1]).ShouldContain("Permission denied", Case.Sensitive, results[1].ToString());
    }

    // The cache is the call's: what the file tools change between two execs, the second one sees.
    [SkippableFact]
    public async Task TheNextExec_SeesWhatTheToolsChangedBetweenThem()
    {
        Skip.IfNot(fixture.Available, "Docker is not available");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var client = await fixture.ConnectAsync(cts.Token);
        var (vault, _) = Mounts();
        var registry = BridgeFixtures.Registry((vault, "/vault", null));

        var first = await ExecAsync(client, "cat /vault/inbox.md", fixture.Bridge.Mint(registry, BridgeFixtures.Everything, null, null), cts.Token);
        vault.Files["inbox.md"] = "changed by a tool\n";
        var second = await ExecAsync(client, "cat /vault/inbox.md", fixture.Bridge.Mint(registry, BridgeFixtures.Everything, null, null), cts.Token);

        Stdout(first).ShouldBe("nothing to see\n");
        Stdout(second).ShouldBe("changed by a tool\n");
    }

    // A tree stays practical to search from the shell: a recursive grep costs the mount one listing per
    // directory, at most one attribute per entry and one read per file — the daemon's cache for the
    // call — however long a busy machine takes over it. Counted on the mount rather than timed, since a
    // time bound measured the machine and failed with the cache working; and counted over a hundred
    // files rather than a vault's thousand, since the cache has no size to outgrow and each entry is
    // asked for the same way whatever their number (a thousand were twelve seconds of the run).
    [SkippableFact]
    public async Task ARecursiveGrepOverATree_CostsTheMountOnePassOverIt()
    {
        Skip.IfNot(fixture.Available, "Docker is not available");
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        await using var client = await fixture.ConnectAsync(cts.Token);
        const int directories = 10;
        var files = Enumerable.Range(0, directories)
            .SelectMany(d => Enumerable.Range(0, 10).Select(f => (Path: $"d{d}/n{f}.md", Text: f == 0 ? "TODO here\n" : "nothing\n")))
            .ToDictionary(x => x.Path, x => x.Text);
        var vault = new MemoryDisk("vault", files);
        var call = fixture.Bridge.Mint(BridgeFixtures.Registry((vault, "/vault", null)), BridgeFixtures.Everything, null, null);

        var result = await ExecAsync(client, "grep -rl TODO /vault | wc -l", call, cts.Token);

        Stdout(result).ShouldBe($"{directories}\n", result.ToString());
        vault.Globs.ShouldBeLessThanOrEqualTo(directories + 1, "one listing per directory");
        vault.Reads.ShouldBeLessThanOrEqualTo(files.Count, "one read per file");
        vault.Infos.ShouldBeLessThanOrEqualTo(files.Count + directories + 1, "at most one attribute per entry");
    }

    // An exec the agent minted nothing for serves nothing.
    [SkippableFact]
    public async Task AnExecWithNoToken_SeesNoMounts()
    {
        Skip.IfNot(fixture.Available, "Docker is not available");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var client = await fixture.ConnectAsync(cts.Token);

        var result = await ExecAsync(client, "ls -A /vfs | wc -l", null, cts.Token);

        Stdout(result).ShouldBe("0\n", result.ToString());
    }

    private static string Stdout(JsonElement result) =>
        result.TryGetProperty("stdout", out var stdout) ? stdout.GetString()! : result.ToString();

    private static async Task<JsonElement> ExecAsync(McpClient client, string command, VfsCall? call, CancellationToken ct)
    {
        var result = await client.CallToolAsync(new CallToolRequestParams
        {
            Name = "fs_exec",
            Arguments = new Dictionary<string, JsonElement>
            {
                ["path"] = JsonSerializer.SerializeToElement(""),
                ["command"] = JsonSerializer.SerializeToElement(command)
            },
            Meta = call is null ? null : new JsonObject { [VfsBridgeGrant.MetaKey] = new VfsBridgeGrant(call.Token).ToMeta() }
        }, cancellationToken: ct);

        return JsonDocument.Parse(string.Join("\n", result.Content.OfType<TextContentBlock>().Select(c => c.Text)))
            .RootElement.Clone();
    }
}