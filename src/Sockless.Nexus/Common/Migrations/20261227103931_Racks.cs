using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Sockless.Nexus.Common.Migrations;

/// <inheritdoc />
public partial class _20261227103931_Racks : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "Cables",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                Kind = table.Column<string>(type: "text", nullable: false),
                FromId = table.Column<Guid>(type: "uuid", nullable: false),
                FromInterfaceId = table.Column<Guid>(type: "uuid", nullable: true),
                ToId = table.Column<Guid>(type: "uuid", nullable: false),
                ToInterfaceId = table.Column<Guid>(type: "uuid", nullable: true),
                Socket = table.Column<string>(type: "text", nullable: true),
                Label = table.Column<string>(type: "text", nullable: true),
                Notes = table.Column<string>(type: "text", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Cables", x => x.Id);
                table.ForeignKey(
                    name: "FK_Cables_Devices_FromId",
                    column: x => x.FromId,
                    principalTable: "Devices",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_Cables_Devices_ToId",
                    column: x => x.ToId,
                    principalTable: "Devices",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_Cables_Interfaces_FromInterfaceId",
                    column: x => x.FromInterfaceId,
                    principalTable: "Interfaces",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.SetNull);
                table.ForeignKey(
                    name: "FK_Cables_Interfaces_ToInterfaceId",
                    column: x => x.ToInterfaceId,
                    principalTable: "Interfaces",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.SetNull);
            });

        migrationBuilder.CreateTable(
            name: "Racks",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                Name = table.Column<string>(type: "text", nullable: false),
                LocationId = table.Column<Guid>(type: "uuid", nullable: true),
                Height = table.Column<int>(type: "integer", nullable: false),
                CountsFromTop = table.Column<bool>(type: "boolean", nullable: false),
                Notes = table.Column<string>(type: "text", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Racks", x => x.Id);
                table.ForeignKey(
                    name: "FK_Racks_Locations_LocationId",
                    column: x => x.LocationId,
                    principalTable: "Locations",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateTable(
            name: "RackItem",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                RackId = table.Column<Guid>(type: "uuid", nullable: false),
                DeviceId = table.Column<Guid>(type: "uuid", nullable: true),
                Label = table.Column<string>(type: "text", nullable: true),
                Unit = table.Column<int>(type: "integer", nullable: false),
                Height = table.Column<int>(type: "integer", nullable: false),
                Face = table.Column<string>(type: "text", nullable: false),
                IsHalfDepth = table.Column<bool>(type: "boolean", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_RackItem", x => x.Id);
                table.ForeignKey(
                    name: "FK_RackItem_Devices_DeviceId",
                    column: x => x.DeviceId,
                    principalTable: "Devices",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_RackItem_Racks_RackId",
                    column: x => x.RackId,
                    principalTable: "Racks",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_Cables_FromId",
            table: "Cables",
            column: "FromId");

        migrationBuilder.CreateIndex(
            name: "IX_Cables_FromInterfaceId",
            table: "Cables",
            column: "FromInterfaceId");

        migrationBuilder.CreateIndex(
            name: "IX_Cables_ToId",
            table: "Cables",
            column: "ToId");

        migrationBuilder.CreateIndex(
            name: "IX_Cables_ToInterfaceId",
            table: "Cables",
            column: "ToInterfaceId");

        migrationBuilder.CreateIndex(
            name: "IX_RackItem_DeviceId",
            table: "RackItem",
            column: "DeviceId",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_RackItem_RackId",
            table: "RackItem",
            column: "RackId");

        migrationBuilder.CreateIndex(
            name: "IX_Racks_LocationId",
            table: "Racks",
            column: "LocationId");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "Cables");

        migrationBuilder.DropTable(
            name: "RackItem");

        migrationBuilder.DropTable(
            name: "Racks");
    }
}
