using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Sockless.Nexus.Common.Migrations;

/// <inheritdoc />
public partial class _20270102111952_SoftwareTroubles : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "Troubles",
            table: "Machines",
            type: "jsonb",
            nullable: true);

        migrationBuilder.AddColumn<bool>(
            name: "KnowsCheck",
            table: "Agents",
            type: "boolean",
            nullable: false,
            defaultValue: false);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "Troubles",
            table: "Machines");

        migrationBuilder.DropColumn(
            name: "KnowsCheck",
            table: "Agents");
    }
}
