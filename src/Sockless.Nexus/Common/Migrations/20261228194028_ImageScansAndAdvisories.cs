using System;
using System.Collections.Generic;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Sockless.Nexus.Common.Migrations;

/// <inheritdoc />
public partial class _20261228194028_ImageScansAndAdvisories : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "Advisories",
            columns: table => new
            {
                Url = table.Column<string>(type: "text", nullable: false),
                Publisher = table.Column<string>(type: "text", nullable: false),
                Title = table.Column<string>(type: "text", nullable: false),
                Summary = table.Column<string>(type: "text", nullable: false),
                PublishedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                Cves = table.Column<List<string>>(type: "text[]", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Advisories", x => x.Url);
            });

        migrationBuilder.CreateTable(
            name: "ImageScans",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                SourceId = table.Column<Guid>(type: "uuid", nullable: false),
                ImageId = table.Column<string>(type: "text", nullable: false),
                Facts = table.Column<string>(type: "jsonb", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_ImageScans", x => x.Id);
                table.ForeignKey(
                    name: "FK_ImageScans_Sources_SourceId",
                    column: x => x.SourceId,
                    principalTable: "Sources",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "Ratings",
            columns: table => new
            {
                Cve = table.Column<string>(type: "text", nullable: false),
                Severity = table.Column<int>(type: "integer", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Ratings", x => x.Cve);
            });

        migrationBuilder.CreateIndex(
            name: "IX_Advisories_PublishedAt",
            table: "Advisories",
            column: "PublishedAt");

        migrationBuilder.CreateIndex(
            name: "IX_ImageScans_SourceId_ImageId",
            table: "ImageScans",
            columns: new[] { "SourceId", "ImageId" },
            unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "Advisories");

        migrationBuilder.DropTable(
            name: "ImageScans");

        migrationBuilder.DropTable(
            name: "Ratings");
    }
}
