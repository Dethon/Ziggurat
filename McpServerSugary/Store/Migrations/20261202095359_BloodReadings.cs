using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace McpServerSugary.Store.Migrations;

/// <inheritdoc />
public partial class BloodReadings : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "BloodReadings",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "TEXT", nullable: false),
                UserId = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                TenantId = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                MeasuredAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                MgPerDl = table.Column<double>(type: "REAL", nullable: false),
                Note = table.Column<string>(type: "TEXT", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_BloodReadings", x => x.Id);
            });

        migrationBuilder.CreateIndex(
            name: "IX_BloodReadings_MeasuredAt",
            table: "BloodReadings",
            column: "MeasuredAt");

        migrationBuilder.CreateIndex(
            name: "IX_BloodReadings_UserId",
            table: "BloodReadings",
            column: "UserId");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "BloodReadings");
    }
}