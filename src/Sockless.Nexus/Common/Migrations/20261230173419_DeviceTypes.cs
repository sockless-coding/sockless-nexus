using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Sockless.Nexus.Common.Migrations;

/// <inheritdoc />
public partial class _20261230173419_DeviceTypes : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<Guid>(
            name: "TypeId",
            table: "Devices",
            type: "uuid",
            nullable: true);

        migrationBuilder.CreateTable(
            name: "DeviceTypes",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                Name = table.Column<string>(type: "text", nullable: false),
                Icon = table.Column<string>(type: "text", nullable: false),
                IsSmartHome = table.Column<bool>(type: "boolean", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_DeviceTypes", x => x.Id);
            });

        migrationBuilder.CreateIndex(
            name: "IX_Devices_TypeId",
            table: "Devices",
            column: "TypeId");

        migrationBuilder.AddForeignKey(
            name: "FK_Devices_DeviceTypes_TypeId",
            table: "Devices",
            column: "TypeId",
            principalTable: "DeviceTypes",
            principalColumn: "Id",
            onDelete: ReferentialAction.Restrict);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropForeignKey(
            name: "FK_Devices_DeviceTypes_TypeId",
            table: "Devices");

        migrationBuilder.DropTable(
            name: "DeviceTypes");

        migrationBuilder.DropIndex(
            name: "IX_Devices_TypeId",
            table: "Devices");

        migrationBuilder.DropColumn(
            name: "TypeId",
            table: "Devices");
    }
}
