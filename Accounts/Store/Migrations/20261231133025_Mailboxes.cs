using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Accounts.Store.Migrations;

/// <inheritdoc />
public partial class Mailboxes : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "Mailboxes",
            columns: table => new
            {
                Id = table.Column<string>(maxLength: 64, nullable: false),
                TenantId = table.Column<string>(maxLength: 64, nullable: false),
                UserId = table.Column<string>(maxLength: 64, nullable: false),
                Provider = table.Column<string>(maxLength: 32, nullable: false),
                Subject = table.Column<string>(maxLength: 255, nullable: false),
                Address = table.Column<string>(maxLength: 320, nullable: false),
                SignIn = table.Column<byte[]>(nullable: true),
                LinkedAt = table.Column<DateTime>(nullable: false),
                LastWorkedAt = table.Column<DateTime>(nullable: false),
                FailingSince = table.Column<DateTime>(nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Mailboxes", x => x.Id);
                table.ForeignKey(
                    name: "FK_Mailboxes_Users_UserId",
                    column: x => x.UserId,
                    principalTable: "Users",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateIndex(
            name: "IX_Mailboxes_UserId_Provider_Subject",
            table: "Mailboxes",
            columns: new[] { "UserId", "Provider", "Subject" },
            unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "Mailboxes");
    }
}