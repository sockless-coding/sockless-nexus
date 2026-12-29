using System;
using System.Collections.Generic;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Sockless.Nexus.Common.Migrations;

/// <inheritdoc />
public partial class _20261229201825_SoftwareLogs : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "SoftwareLogs",
            columns: table => new
            {
                JobId = table.Column<Guid>(type: "uuid", nullable: false),
                Lines = table.Column<List<string>>(type: "text[]", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_SoftwareLogs", x => x.JobId);
                table.ForeignKey(
                    name: "FK_SoftwareLogs_SoftwareJobs_JobId",
                    column: x => x.JobId,
                    principalTable: "SoftwareJobs",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "SoftwareLogs");
    }
}
