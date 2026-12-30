using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Sockless.Nexus.Common.Migrations;

/// <inheritdoc />
public partial class _20261230082526_RunningAndAway : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<bool>(
            name: "IsRunning",
            table: "Devices",
            type: "boolean",
            nullable: true);

        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "SilenceSeenAt",
            table: "Agents",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "WhenSilent",
            table: "Agents",
            type: "text",
            nullable: false,
            defaultValue: "Learned");

        migrationBuilder.CreateTable(
            name: "AgentAbsences",
            columns: table => new
            {
                SourceId = table.Column<Guid>(type: "uuid", nullable: false),
                From = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                Until = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_AgentAbsences", x => new { x.SourceId, x.From });
                table.ForeignKey(
                    name: "FK_AgentAbsences_Sources_SourceId",
                    column: x => x.SourceId,
                    principalTable: "Sources",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        // Learns from the reports that are still there: a gap is an absence when Nexus heard from somebody else in it, long enough
        // before the agent came back. Without that, Nexus itself may have been off.
        migrationBuilder.Sql("""
            INSERT INTO "AgentAbsences" ("SourceId", "From", "Until")
            SELECT g."SourceId", g."From", g."Until"
            FROM (
                SELECT r."SourceId", r."StartedAt" AS "Until", LAG(r."StartedAt") OVER (PARTITION BY r."SourceId" ORDER BY r."StartedAt") AS "From", s."IntervalMinutes" * INTERVAL '1 minute' AS "Every"
                FROM "Runs" r JOIN "Agents" a ON a."SourceId" = r."SourceId" JOIN "Sources" s ON s."Id" = r."SourceId"
            ) g
            WHERE EXISTS (SELECT 1 FROM "Runs" o WHERE o."SourceId" <> g."SourceId" AND o."StartedAt" > g."From" + 3 * g."Every" + INTERVAL '5 minutes' AND o."StartedAt" <= g."Until" - g."Every" - INTERVAL '5 minutes')
            ON CONFLICT DO NOTHING;
            """);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "AgentAbsences");

        migrationBuilder.DropColumn(
            name: "IsRunning",
            table: "Devices");

        migrationBuilder.DropColumn(
            name: "SilenceSeenAt",
            table: "Agents");

        migrationBuilder.DropColumn(
            name: "WhenSilent",
            table: "Agents");
    }
}
