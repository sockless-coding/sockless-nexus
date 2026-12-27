using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Sockless.Nexus.Common.Migrations;

/// <inheritdoc />
public partial class _20261227091430_Collection : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<Guid>(
            name: "DiscoveredParentId",
            table: "Devices",
            type: "uuid",
            nullable: true);

        migrationBuilder.AddColumn<bool>(
            name: "IsTransient",
            table: "Devices",
            type: "boolean",
            nullable: false,
            defaultValue: false);

        migrationBuilder.CreateTable(
            name: "Distinctions",
            columns: table => new
            {
                FirstId = table.Column<Guid>(type: "uuid", nullable: false),
                SecondId = table.Column<Guid>(type: "uuid", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Distinctions", x => new { x.FirstId, x.SecondId });
                table.ForeignKey(
                    name: "FK_Distinctions_Devices_FirstId",
                    column: x => x.FirstId,
                    principalTable: "Devices",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_Distinctions_Devices_SecondId",
                    column: x => x.SecondId,
                    principalTable: "Devices",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "Sources",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                Name = table.Column<string>(type: "text", nullable: false),
                Kind = table.Column<string>(type: "text", nullable: false),
                Address = table.Column<string>(type: "text", nullable: false),
                Fields = table.Column<string>(type: "text", nullable: false),
                Pin = table.Column<string>(type: "text", nullable: true),
                Enabled = table.Column<bool>(type: "boolean", nullable: false),
                IntervalMinutes = table.Column<int>(type: "integer", nullable: false),
                NextRunAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                Failures = table.Column<int>(type: "integer", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Sources", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "Records",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                SourceId = table.Column<Guid>(type: "uuid", nullable: false),
                Key = table.Column<string>(type: "text", nullable: false),
                Facts = table.Column<string>(type: "jsonb", nullable: false),
                FirstSeenAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                LastSeenAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                MissingSince = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                DeviceId = table.Column<Guid>(type: "uuid", nullable: true),
                Pinned = table.Column<bool>(type: "boolean", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Records", x => x.Id);
                table.ForeignKey(
                    name: "FK_Records_Devices_DeviceId",
                    column: x => x.DeviceId,
                    principalTable: "Devices",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.SetNull);
                table.ForeignKey(
                    name: "FK_Records_Sources_SourceId",
                    column: x => x.SourceId,
                    principalTable: "Sources",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "Runs",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                SourceId = table.Column<Guid>(type: "uuid", nullable: false),
                StartedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                EndedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                Outcome = table.Column<string>(type: "text", nullable: false),
                Devices = table.Column<int>(type: "integer", nullable: false),
                Message = table.Column<string>(type: "text", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Runs", x => x.Id);
                table.ForeignKey(
                    name: "FK_Runs_Sources_SourceId",
                    column: x => x.SourceId,
                    principalTable: "Sources",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_Devices_DiscoveredParentId",
            table: "Devices",
            column: "DiscoveredParentId");

        migrationBuilder.CreateIndex(
            name: "IX_Distinctions_SecondId",
            table: "Distinctions",
            column: "SecondId");

        migrationBuilder.CreateIndex(
            name: "IX_Records_DeviceId",
            table: "Records",
            column: "DeviceId");

        migrationBuilder.CreateIndex(
            name: "IX_Records_SourceId_Key",
            table: "Records",
            columns: new[] { "SourceId", "Key" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_Runs_SourceId_StartedAt",
            table: "Runs",
            columns: new[] { "SourceId", "StartedAt" });

        migrationBuilder.AddForeignKey(
            name: "FK_Devices_Devices_DiscoveredParentId",
            table: "Devices",
            column: "DiscoveredParentId",
            principalTable: "Devices",
            principalColumn: "Id",
            onDelete: ReferentialAction.SetNull);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropForeignKey(
            name: "FK_Devices_Devices_DiscoveredParentId",
            table: "Devices");

        migrationBuilder.DropTable(
            name: "Distinctions");

        migrationBuilder.DropTable(
            name: "Records");

        migrationBuilder.DropTable(
            name: "Runs");

        migrationBuilder.DropTable(
            name: "Sources");

        migrationBuilder.DropIndex(
            name: "IX_Devices_DiscoveredParentId",
            table: "Devices");

        migrationBuilder.DropColumn(
            name: "DiscoveredParentId",
            table: "Devices");

        migrationBuilder.DropColumn(
            name: "IsTransient",
            table: "Devices");
    }
}
