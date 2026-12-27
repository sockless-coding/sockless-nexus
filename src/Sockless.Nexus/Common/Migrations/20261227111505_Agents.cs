using System;
using System.Collections.Generic;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Sockless.Nexus.Common.Migrations;

/// <inheritdoc />
public partial class _20261227111505_Agents : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "Agents",
            columns: table => new
            {
                SourceId = table.Column<Guid>(type: "uuid", nullable: false),
                CredentialHash = table.Column<string>(type: "text", nullable: false),
                Version = table.Column<string>(type: "text", nullable: false),
                System = table.Column<string>(type: "text", nullable: false),
                EnrolledAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                LastContactAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                LastReportAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                Networks = table.Column<List<string>>(type: "text[]", nullable: false),
                ScanNetworks = table.Column<List<string>>(type: "text[]", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Agents", x => x.SourceId);
                table.ForeignKey(
                    name: "FK_Agents_Sources_SourceId",
                    column: x => x.SourceId,
                    principalTable: "Sources",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "Invitations",
            columns: table => new
            {
                TokenHash = table.Column<string>(type: "text", nullable: false),
                ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Invitations", x => x.TokenHash);
            });

        migrationBuilder.CreateIndex(
            name: "IX_Agents_CredentialHash",
            table: "Agents",
            column: "CredentialHash",
            unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "Agents");

        migrationBuilder.DropTable(
            name: "Invitations");
    }
}
