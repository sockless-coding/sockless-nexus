using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Sockless.Nexus.Common.Migrations;

/// <inheritdoc />
public partial class _20270102083359_Reports : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "Reports",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                From = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                To = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                MadeAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                By = table.Column<string>(type: "text", nullable: true),
                Sections = table.Column<string>(type: "jsonb", nullable: false),
                SendUntil = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Reports", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "ReportSchedules",
            columns: table => new
            {
                Id = table.Column<int>(type: "integer", nullable: false),
                Cadence = table.Column<string>(type: "text", nullable: false),
                At = table.Column<TimeOnly>(type: "time without time zone", nullable: false),
                Send = table.Column<bool>(type: "boolean", nullable: false),
                Address = table.Column<string>(type: "text", nullable: false),
                LastDue = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_ReportSchedules", x => x.Id);
            });

        migrationBuilder.CreateIndex(
            name: "IX_Reports_MadeAt",
            table: "Reports",
            column: "MadeAt");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "Reports");

        migrationBuilder.DropTable(
            name: "ReportSchedules");
    }
}
