using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Sockless.Nexus.Common.Migrations;

/// <inheritdoc />
public partial class _20261227100323_Changes : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<bool>(
            name: "ChangesEnabled",
            table: "Sources",
            type: "boolean",
            nullable: false,
            defaultValue: false);

        migrationBuilder.CreateTable(
            name: "Changes",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                Request = table.Column<string>(type: "jsonb", nullable: false),
                Summary = table.Column<string>(type: "text", nullable: false),
                By = table.Column<string>(type: "text", nullable: false),
                SourceId = table.Column<Guid>(type: "uuid", nullable: true),
                DeviceId = table.Column<Guid>(type: "uuid", nullable: true),
                DeviceName = table.Column<string>(type: "text", nullable: false),
                Values = table.Column<string>(type: "jsonb", nullable: false),
                Affected = table.Column<string>(type: "jsonb", nullable: false),
                Notes = table.Column<string>(type: "jsonb", nullable: false),
                Undo = table.Column<string>(type: "jsonb", nullable: false),
                UndoOf = table.Column<Guid>(type: "uuid", nullable: true),
                Outcome = table.Column<string>(type: "text", nullable: false),
                Message = table.Column<string>(type: "text", nullable: true),
                ProposedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                StartedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                EndedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Changes", x => x.Id);
                table.ForeignKey(
                    name: "FK_Changes_Devices_DeviceId",
                    column: x => x.DeviceId,
                    principalTable: "Devices",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.SetNull);
                table.ForeignKey(
                    name: "FK_Changes_Sources_SourceId",
                    column: x => x.SourceId,
                    principalTable: "Sources",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.SetNull);
            });

        migrationBuilder.CreateIndex(
            name: "IX_Changes_DeviceId_ProposedAt",
            table: "Changes",
            columns: new[] { "DeviceId", "ProposedAt" });

        migrationBuilder.CreateIndex(
            name: "IX_Changes_Outcome",
            table: "Changes",
            column: "Outcome");

        migrationBuilder.CreateIndex(
            name: "IX_Changes_SourceId",
            table: "Changes",
            column: "SourceId");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "Changes");

        migrationBuilder.DropColumn(
            name: "ChangesEnabled",
            table: "Sources");
    }
}
