using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Accounts.Store.Migrations;

/// <inheritdoc />
public partial class WebChatUsers : Migration
{
    // On for every person already there, so nobody loses the chat they had (user's decision, 2026-12-04);
    // the stores write the column on every person they make after, off for a member unless asked.
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<bool>(
            name: "UsesWebChat",
            table: "Users",
            nullable: false,
            defaultValue: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "UsesWebChat",
            table: "Users");
    }
}