using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Sockless.Nexus.Common.Migrations;

/// <inheritdoc />
public partial class _20261227095052_Topology : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "Links",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                DeviceId = table.Column<Guid>(type: "uuid", nullable: false),
                InterfaceId = table.Column<Guid>(type: "uuid", nullable: true),
                UplinkId = table.Column<Guid>(type: "uuid", nullable: false),
                UplinkInterfaceId = table.Column<Guid>(type: "uuid", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Links", x => x.Id);
                table.ForeignKey(
                    name: "FK_Links_Devices_DeviceId",
                    column: x => x.DeviceId,
                    principalTable: "Devices",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_Links_Devices_UplinkId",
                    column: x => x.UplinkId,
                    principalTable: "Devices",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_Links_Interfaces_InterfaceId",
                    column: x => x.InterfaceId,
                    principalTable: "Interfaces",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.SetNull);
                table.ForeignKey(
                    name: "FK_Links_Interfaces_UplinkInterfaceId",
                    column: x => x.UplinkInterfaceId,
                    principalTable: "Interfaces",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.SetNull);
            });

        migrationBuilder.CreateTable(
            name: "Protections",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                DeviceId = table.Column<Guid>(type: "uuid", nullable: false),
                InterfaceId = table.Column<Guid>(type: "uuid", nullable: true),
                IsNexus = table.Column<bool>(type: "boolean", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Protections", x => x.Id);
                table.ForeignKey(
                    name: "FK_Protections_Devices_DeviceId",
                    column: x => x.DeviceId,
                    principalTable: "Devices",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_Protections_Interfaces_InterfaceId",
                    column: x => x.InterfaceId,
                    principalTable: "Interfaces",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_Links_DeviceId",
            table: "Links",
            column: "DeviceId",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_Links_InterfaceId",
            table: "Links",
            column: "InterfaceId");

        migrationBuilder.CreateIndex(
            name: "IX_Links_UplinkId",
            table: "Links",
            column: "UplinkId");

        migrationBuilder.CreateIndex(
            name: "IX_Links_UplinkInterfaceId",
            table: "Links",
            column: "UplinkInterfaceId");

        migrationBuilder.CreateIndex(
            name: "IX_Protections_DeviceId",
            table: "Protections",
            column: "DeviceId");

        migrationBuilder.CreateIndex(
            name: "IX_Protections_InterfaceId",
            table: "Protections",
            column: "InterfaceId");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "Links");

        migrationBuilder.DropTable(
            name: "Protections");
    }
}
