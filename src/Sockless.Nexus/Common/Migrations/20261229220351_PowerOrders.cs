using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Sockless.Nexus.Common.Migrations;

/// <inheritdoc />
public partial class _20261229220351_PowerOrders : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "Wake",
            table: "SoftwareJobs",
            type: "jsonb",
            nullable: true);

        migrationBuilder.AddColumn<bool>(
            name: "KnowsPower",
            table: "Agents",
            type: "boolean",
            nullable: false,
            defaultValue: false);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "Wake",
            table: "SoftwareJobs");

        migrationBuilder.DropColumn(
            name: "KnowsPower",
            table: "Agents");
    }
}
