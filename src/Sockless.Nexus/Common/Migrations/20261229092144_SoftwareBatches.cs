using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Sockless.Nexus.Common.Migrations;

/// <inheritdoc />
public partial class _20261229092144_SoftwareBatches : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<Guid>(
            name: "BatchId",
            table: "SoftwareJobs",
            type: "uuid",
            nullable: true);

        migrationBuilder.CreateIndex(
            name: "IX_SoftwareJobs_BatchId",
            table: "SoftwareJobs",
            column: "BatchId");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_SoftwareJobs_BatchId",
            table: "SoftwareJobs");

        migrationBuilder.DropColumn(
            name: "BatchId",
            table: "SoftwareJobs");
    }
}
