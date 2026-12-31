using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Sockless.Nexus.Common.Migrations;

/// <inheritdoc />
public partial class _20261231183434_RackShelves : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<int>(
            name: "Left",
            table: "RackItem",
            type: "integer",
            nullable: false,
            defaultValue: 0);

        migrationBuilder.AddColumn<Guid>(
            name: "StandsOnId",
            table: "RackItem",
            type: "uuid",
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "Width",
            table: "RackItem",
            type: "integer",
            nullable: false,
            defaultValue: 450);

        migrationBuilder.CreateIndex(
            name: "IX_RackItem_StandsOnId",
            table: "RackItem",
            column: "StandsOnId");

        migrationBuilder.AddForeignKey(
            name: "FK_RackItem_RackItem_StandsOnId",
            table: "RackItem",
            column: "StandsOnId",
            principalTable: "RackItem",
            principalColumn: "Id",
            onDelete: ReferentialAction.SetNull);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropForeignKey(
            name: "FK_RackItem_RackItem_StandsOnId",
            table: "RackItem");

        migrationBuilder.DropIndex(
            name: "IX_RackItem_StandsOnId",
            table: "RackItem");

        migrationBuilder.DropColumn(
            name: "Left",
            table: "RackItem");

        migrationBuilder.DropColumn(
            name: "StandsOnId",
            table: "RackItem");

        migrationBuilder.DropColumn(
            name: "Width",
            table: "RackItem");
    }
}
