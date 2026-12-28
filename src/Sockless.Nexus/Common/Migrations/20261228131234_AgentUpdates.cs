using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Sockless.Nexus.Common.Migrations;

/// <inheritdoc />
public partial class _20261228131234_AgentUpdates : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<bool>(
            name: "AutoUpdate",
            table: "Agents",
            type: "boolean",
            nullable: false,
            defaultValue: true);

        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "UpdateAskedAt",
            table: "Agents",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "UpdateProblem",
            table: "Agents",
            type: "text",
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "AutoUpdate",
            table: "Agents");

        migrationBuilder.DropColumn(
            name: "UpdateAskedAt",
            table: "Agents");

        migrationBuilder.DropColumn(
            name: "UpdateProblem",
            table: "Agents");
    }
}
