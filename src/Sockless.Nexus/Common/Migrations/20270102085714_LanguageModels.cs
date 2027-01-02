using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Sockless.Nexus.Common.Migrations;

/// <inheritdoc />
public partial class _20270102085714_LanguageModels : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<bool>(
            name: "Summarise",
            table: "ReportSchedules",
            type: "boolean",
            nullable: false,
            defaultValue: false);

        migrationBuilder.AddColumn<string>(
            name: "Summary",
            table: "Reports",
            type: "text",
            nullable: true);

        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "SummaryAskedAt",
            table: "Reports",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "SummaryAt",
            table: "Reports",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "SummaryBy",
            table: "Reports",
            type: "text",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "SummaryProblem",
            table: "Reports",
            type: "text",
            nullable: true);

        migrationBuilder.CreateTable(
            name: "ModelServers",
            columns: table => new
            {
                Id = table.Column<int>(type: "integer", nullable: false),
                Api = table.Column<string>(type: "text", nullable: false),
                Address = table.Column<string>(type: "text", nullable: false),
                Model = table.Column<string>(type: "text", nullable: false),
                ProtectedKey = table.Column<string>(type: "text", nullable: false),
                Pin = table.Column<string>(type: "text", nullable: true),
                AskWhenUnknown = table.Column<bool>(type: "boolean", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_ModelServers", x => x.Id);
            });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "ModelServers");

        migrationBuilder.DropColumn(
            name: "Summarise",
            table: "ReportSchedules");

        migrationBuilder.DropColumn(
            name: "Summary",
            table: "Reports");

        migrationBuilder.DropColumn(
            name: "SummaryAskedAt",
            table: "Reports");

        migrationBuilder.DropColumn(
            name: "SummaryAt",
            table: "Reports");

        migrationBuilder.DropColumn(
            name: "SummaryBy",
            table: "Reports");

        migrationBuilder.DropColumn(
            name: "SummaryProblem",
            table: "Reports");
    }
}
