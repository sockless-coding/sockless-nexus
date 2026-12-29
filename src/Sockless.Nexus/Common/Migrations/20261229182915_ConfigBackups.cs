using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Sockless.Nexus.Common.Migrations;

/// <inheritdoc />
public partial class _20261229182915_ConfigBackups : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<int>(
            name: "BackupFailures",
            table: "Sources",
            type: "integer",
            nullable: false,
            defaultValue: 0);

        migrationBuilder.AddColumn<string>(
            name: "BackupProblem",
            table: "Sources",
            type: "text",
            nullable: true);

        migrationBuilder.AddColumn<bool>(
            name: "BackupsEnabled",
            table: "Sources",
            type: "boolean",
            nullable: false,
            defaultValue: false);

        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "NextBackupAt",
            table: "Sources",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.CreateTable(
            name: "ConfigBackups",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                SourceId = table.Column<Guid>(type: "uuid", nullable: false),
                Format = table.Column<string>(type: "text", nullable: false),
                TakenAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                CheckedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                Content = table.Column<byte[]>(type: "bytea", nullable: false),
                Size = table.Column<int>(type: "integer", nullable: false),
                Note = table.Column<string>(type: "text", nullable: true),
                Added = table.Column<int>(type: "integer", nullable: true),
                Removed = table.Column<int>(type: "integer", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_ConfigBackups", x => x.Id);
                table.ForeignKey(
                    name: "FK_ConfigBackups_Sources_SourceId",
                    column: x => x.SourceId,
                    principalTable: "Sources",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_ConfigBackups_SourceId_TakenAt",
            table: "ConfigBackups",
            columns: new[] { "SourceId", "TakenAt" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "ConfigBackups");

        migrationBuilder.DropColumn(
            name: "BackupFailures",
            table: "Sources");

        migrationBuilder.DropColumn(
            name: "BackupProblem",
            table: "Sources");

        migrationBuilder.DropColumn(
            name: "BackupsEnabled",
            table: "Sources");

        migrationBuilder.DropColumn(
            name: "NextBackupAt",
            table: "Sources");
    }
}
