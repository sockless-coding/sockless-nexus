using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Sockless.Nexus.Common.Migrations;

/// <inheritdoc />
public partial class _20261231120806_BackupDays : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<int>(
            name: "BackupDays",
            table: "AlertSettings",
            type: "integer",
            nullable: false,
            defaultValue: 8); // as for new ones: with 0, every backup would be too old at once
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "BackupDays",
            table: "AlertSettings");
    }
}
