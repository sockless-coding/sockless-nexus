using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Sockless.Nexus.Common.Migrations;

/// <inheritdoc />
public partial class _20261227104857_FloorMaps : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "FloorMaps",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                Name = table.Column<string>(type: "text", nullable: false),
                LocationId = table.Column<Guid>(type: "uuid", nullable: true),
                Width = table.Column<int>(type: "integer", nullable: false),
                Height = table.Column<int>(type: "integer", nullable: false),
                ImageHash = table.Column<string>(type: "text", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_FloorMaps", x => x.Id);
                table.ForeignKey(
                    name: "FK_FloorMaps_Locations_LocationId",
                    column: x => x.LocationId,
                    principalTable: "Locations",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateTable(
            name: "FloorImages",
            columns: table => new
            {
                MapId = table.Column<Guid>(type: "uuid", nullable: false),
                Content = table.Column<byte[]>(type: "bytea", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_FloorImages", x => x.MapId);
                table.ForeignKey(
                    name: "FK_FloorImages_FloorMaps_MapId",
                    column: x => x.MapId,
                    principalTable: "FloorMaps",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "Pins",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                MapId = table.Column<Guid>(type: "uuid", nullable: false),
                DeviceId = table.Column<Guid>(type: "uuid", nullable: true),
                RackId = table.Column<Guid>(type: "uuid", nullable: true),
                X = table.Column<double>(type: "double precision", nullable: false),
                Y = table.Column<double>(type: "double precision", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Pins", x => x.Id);
                table.ForeignKey(
                    name: "FK_Pins_Devices_DeviceId",
                    column: x => x.DeviceId,
                    principalTable: "Devices",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_Pins_FloorMaps_MapId",
                    column: x => x.MapId,
                    principalTable: "FloorMaps",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_Pins_Racks_RackId",
                    column: x => x.RackId,
                    principalTable: "Racks",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_FloorMaps_LocationId",
            table: "FloorMaps",
            column: "LocationId");

        migrationBuilder.CreateIndex(
            name: "IX_Pins_DeviceId",
            table: "Pins",
            column: "DeviceId",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_Pins_MapId",
            table: "Pins",
            column: "MapId");

        migrationBuilder.CreateIndex(
            name: "IX_Pins_RackId",
            table: "Pins",
            column: "RackId",
            unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "FloorImages");

        migrationBuilder.DropTable(
            name: "Pins");

        migrationBuilder.DropTable(
            name: "FloorMaps");
    }
}
