using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Sockless.Nexus.Common.Migrations;

/// <inheritdoc />
public partial class _20261227112326_HistoryAndAlerts : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<bool>(
            name: "IsUntrusted",
            table: "Sources",
            type: "boolean",
            nullable: false,
            defaultValue: false);

        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "SettledAt",
            table: "Sources",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "NewSince",
            table: "Devices",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.CreateTable(
            name: "Alerts",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                Key = table.Column<string>(type: "text", nullable: false),
                Kind = table.Column<string>(type: "text", nullable: false),
                SubjectId = table.Column<Guid>(type: "uuid", nullable: false),
                Title = table.Column<string>(type: "text", nullable: false),
                Message = table.Column<string>(type: "text", nullable: false),
                Stage = table.Column<int>(type: "integer", nullable: false),
                FirstSeen = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                LastSeen = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                OpenedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                AnnouncedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Alerts", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "AlertSettings",
            columns: table => new
            {
                Id = table.Column<int>(type: "integer", nullable: false),
                WebhookFormat = table.Column<string>(type: "text", nullable: false),
                ProtectedWebhookUrl = table.Column<string>(type: "text", nullable: false),
                WebhookHost = table.Column<string>(type: "text", nullable: false),
                MailServer = table.Column<string>(type: "text", nullable: false),
                MailPort = table.Column<int>(type: "integer", nullable: false),
                MailSecurity = table.Column<string>(type: "text", nullable: false),
                MailUser = table.Column<string>(type: "text", nullable: false),
                ProtectedMailPassword = table.Column<string>(type: "text", nullable: false),
                MailFrom = table.Column<string>(type: "text", nullable: false),
                MailTo = table.Column<string>(type: "text", nullable: false),
                Muted = table.Column<string[]>(type: "text[]", nullable: false),
                WarrantyDays = table.Column<int>(type: "integer", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_AlertSettings", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "Events",
            columns: table => new
            {
                Id = table.Column<long>(type: "bigint", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                At = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                Kind = table.Column<string>(type: "text", nullable: false),
                DeviceId = table.Column<Guid>(type: "uuid", nullable: true),
                Subject = table.Column<string>(type: "text", nullable: false),
                Text = table.Column<string>(type: "text", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Events", x => x.Id);
                table.ForeignKey(
                    name: "FK_Events_Devices_DeviceId",
                    column: x => x.DeviceId,
                    principalTable: "Devices",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.SetNull);
        });

        migrationBuilder.CreateIndex(
            name: "IX_Alerts_Key",
            table: "Alerts",
            column: "Key",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_Events_At",
            table: "Events",
            column: "At");

        migrationBuilder.CreateIndex(
            name: "IX_Events_DeviceId",
            table: "Events",
            column: "DeviceId");

        // Sources that were read before already brought what was there.
        migrationBuilder.Sql("""UPDATE "Sources" s SET "SettledAt" = r."At" FROM (SELECT "SourceId", min("EndedAt") AS "At" FROM "Runs" WHERE "Outcome" = 'Complete' GROUP BY "SourceId") r WHERE r."SourceId" = s."Id";""");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "Alerts");

        migrationBuilder.DropTable(
            name: "AlertSettings");

        migrationBuilder.DropTable(
            name: "Events");

        migrationBuilder.DropColumn(
            name: "IsUntrusted",
            table: "Sources");

        migrationBuilder.DropColumn(
            name: "SettledAt",
            table: "Sources");

        migrationBuilder.DropColumn(
            name: "NewSince",
            table: "Devices");
    }
}
