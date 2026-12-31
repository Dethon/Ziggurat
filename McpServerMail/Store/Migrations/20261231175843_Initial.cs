using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace McpServerMail.Store.Migrations;

/// <inheritdoc />
public partial class _20261231175843_Initial : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "Mailboxes",
            columns: table => new
            {
                Id = table.Column<int>(type: "INTEGER", nullable: false)
                    .Annotation("Sqlite:Autoincrement", true),
                LinkId = table.Column<string>(type: "TEXT", nullable: false),
                TenantId = table.Column<string>(type: "TEXT", nullable: false),
                UserId = table.Column<string>(type: "TEXT", nullable: false),
                Provider = table.Column<string>(type: "TEXT", nullable: false),
                Address = table.Column<string>(type: "TEXT", nullable: false),
                Directory = table.Column<string>(type: "TEXT", nullable: false),
                Ended = table.Column<bool>(type: "INTEGER", nullable: false),
                Stopped = table.Column<bool>(type: "INTEGER", nullable: false),
                BegunAt = table.Column<long>(type: "INTEGER", nullable: true),
                RefreshedAt = table.Column<long>(type: "INTEGER", nullable: true),
                ContactsReadAt = table.Column<long>(type: "INTEGER", nullable: true),
                LastNumber = table.Column<int>(type: "INTEGER", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Mailboxes", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "Contacts",
            columns: table => new
            {
                MailboxId = table.Column<int>(type: "INTEGER", nullable: false),
                Number = table.Column<int>(type: "INTEGER", nullable: false),
                ProviderId = table.Column<string>(type: "TEXT", nullable: false),
                Text = table.Column<string>(type: "TEXT", nullable: false),
                LeftAt = table.Column<long>(type: "INTEGER", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Contacts", x => new { x.MailboxId, x.Number });
                table.ForeignKey(
                    name: "FK_Contacts_Mailboxes_MailboxId",
                    column: x => x.MailboxId,
                    principalTable: "Mailboxes",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "Folders",
            columns: table => new
            {
                Id = table.Column<int>(type: "INTEGER", nullable: false)
                    .Annotation("Sqlite:Autoincrement", true),
                MailboxId = table.Column<int>(type: "INTEGER", nullable: false),
                ProviderId = table.Column<string>(type: "TEXT", nullable: false),
                ParentId = table.Column<string>(type: "TEXT", nullable: true),
                Name = table.Column<string>(type: "TEXT", nullable: false),
                Role = table.Column<string>(type: "TEXT", nullable: true),
                IsOwn = table.Column<bool>(type: "INTEGER", nullable: false),
                Cursor = table.Column<string>(type: "TEXT", nullable: true),
                IsCopied = table.Column<bool>(type: "INTEGER", nullable: false),
                CopiedBackTo = table.Column<long>(type: "INTEGER", nullable: true),
                IsReadAgain = table.Column<bool>(type: "INTEGER", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Folders", x => x.Id);
                table.ForeignKey(
                    name: "FK_Folders_Mailboxes_MailboxId",
                    column: x => x.MailboxId,
                    principalTable: "Mailboxes",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "Operations",
            columns: table => new
            {
                MailboxId = table.Column<int>(type: "INTEGER", nullable: false),
                Number = table.Column<int>(type: "INTEGER", nullable: false),
                What = table.Column<string>(type: "TEXT", nullable: false),
                StartedAt = table.Column<long>(type: "INTEGER", nullable: false),
                AskedAt = table.Column<long>(type: "INTEGER", nullable: true),
                EndedAt = table.Column<long>(type: "INTEGER", nullable: true),
                StoppedBy = table.Column<string>(type: "TEXT", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Operations", x => new { x.MailboxId, x.Number });
                table.ForeignKey(
                    name: "FK_Operations_Mailboxes_MailboxId",
                    column: x => x.MailboxId,
                    principalTable: "Mailboxes",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "Messages",
            columns: table => new
            {
                MailboxId = table.Column<int>(type: "INTEGER", nullable: false),
                Number = table.Column<int>(type: "INTEGER", nullable: false),
                ProviderId = table.Column<string>(type: "TEXT", nullable: false),
                FolderId = table.Column<int>(type: "INTEGER", nullable: true),
                LeftAt = table.Column<long>(type: "INTEGER", nullable: true),
                IsDoubted = table.Column<bool>(type: "INTEGER", nullable: false),
                ThreadId = table.Column<string>(type: "TEXT", nullable: false),
                ReceivedAt = table.Column<long>(type: "INTEGER", nullable: false),
                FromName = table.Column<string>(type: "TEXT", nullable: false),
                FromAddress = table.Column<string>(type: "TEXT", nullable: false),
                To = table.Column<string>(type: "TEXT", nullable: false),
                Cc = table.Column<string>(type: "TEXT", nullable: false),
                Subject = table.Column<string>(type: "TEXT", nullable: false),
                IsRead = table.Column<bool>(type: "INTEGER", nullable: false),
                IsFlagged = table.Column<bool>(type: "INTEGER", nullable: false),
                IsDraft = table.Column<bool>(type: "INTEGER", nullable: false),
                HasAttachments = table.Column<bool>(type: "INTEGER", nullable: false),
                Importance = table.Column<string>(type: "TEXT", nullable: false),
                Categories = table.Column<string>(type: "TEXT", nullable: false),
                Preview = table.Column<string>(type: "TEXT", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Messages", x => new { x.MailboxId, x.Number });
                table.ForeignKey(
                    name: "FK_Messages_Folders_FolderId",
                    column: x => x.FolderId,
                    principalTable: "Folders",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.SetNull);
                table.ForeignKey(
                    name: "FK_Messages_Mailboxes_MailboxId",
                    column: x => x.MailboxId,
                    principalTable: "Mailboxes",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "Steps",
            columns: table => new
            {
                MailboxId = table.Column<int>(type: "INTEGER", nullable: false),
                OperationNumber = table.Column<int>(type: "INTEGER", nullable: false),
                Place = table.Column<int>(type: "INTEGER", nullable: false),
                Number = table.Column<int>(type: "INTEGER", nullable: false),
                Of = table.Column<int>(type: "INTEGER", nullable: false),
                Was = table.Column<int>(type: "INTEGER", nullable: false),
                Becomes = table.Column<int>(type: "INTEGER", nullable: false),
                TextWas = table.Column<string>(type: "TEXT", nullable: true),
                TextBecomes = table.Column<string>(type: "TEXT", nullable: true),
                State = table.Column<int>(type: "INTEGER", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Steps", x => new { x.MailboxId, x.OperationNumber, x.Place });
                table.ForeignKey(
                    name: "FK_Steps_Operations_MailboxId_OperationNumber",
                    columns: x => new { x.MailboxId, x.OperationNumber },
                    principalTable: "Operations",
                    principalColumns: new[] { "MailboxId", "Number" },
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "Drafts",
            columns: table => new
            {
                MailboxId = table.Column<int>(type: "INTEGER", nullable: false),
                Number = table.Column<int>(type: "INTEGER", nullable: false),
                Name = table.Column<string>(type: "TEXT", nullable: false),
                Answers = table.Column<int>(type: "INTEGER", nullable: true),
                Written = table.Column<string>(type: "TEXT", nullable: false),
                TriedAt = table.Column<long>(type: "INTEGER", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Drafts", x => new { x.MailboxId, x.Number });
                table.ForeignKey(
                    name: "FK_Drafts_Messages_MailboxId_Number",
                    columns: x => new { x.MailboxId, x.Number },
                    principalTable: "Messages",
                    principalColumns: new[] { "MailboxId", "Number" },
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_Contacts_MailboxId_ProviderId",
            table: "Contacts",
            columns: new[] { "MailboxId", "ProviderId" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_Folders_MailboxId_ProviderId",
            table: "Folders",
            columns: new[] { "MailboxId", "ProviderId" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_Mailboxes_LinkId",
            table: "Mailboxes",
            column: "LinkId",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_Mailboxes_TenantId_UserId_Directory",
            table: "Mailboxes",
            columns: new[] { "TenantId", "UserId", "Directory" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_Messages_FolderId_ReceivedAt",
            table: "Messages",
            columns: new[] { "FolderId", "ReceivedAt" });

        migrationBuilder.CreateIndex(
            name: "IX_Messages_LeftAt",
            table: "Messages",
            column: "LeftAt",
            filter: "\"LeftAt\" IS NOT NULL");

        migrationBuilder.CreateIndex(
            name: "IX_Messages_MailboxId_ProviderId",
            table: "Messages",
            columns: new[] { "MailboxId", "ProviderId" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_Messages_MailboxId_ThreadId",
            table: "Messages",
            columns: new[] { "MailboxId", "ThreadId" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "Contacts");

        migrationBuilder.DropTable(
            name: "Drafts");

        migrationBuilder.DropTable(
            name: "Steps");

        migrationBuilder.DropTable(
            name: "Messages");

        migrationBuilder.DropTable(
            name: "Operations");

        migrationBuilder.DropTable(
            name: "Folders");

        migrationBuilder.DropTable(
            name: "Mailboxes");
    }
}
