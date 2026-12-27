using System;
using System.Collections.Generic;
using System.Net;
using System.Net.NetworkInformation;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Sockless.Nexus.Common.Migrations;

/// <inheritdoc />
public partial class _20261227085953_Inventory : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "Locations",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                Name = table.Column<string>(type: "text", nullable: false),
                Kind = table.Column<string>(type: "text", nullable: false),
                ParentId = table.Column<Guid>(type: "uuid", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Locations", x => x.Id);
                table.ForeignKey(
                    name: "FK_Locations_Locations_ParentId",
                    column: x => x.ParentId,
                    principalTable: "Locations",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateTable(
            name: "Networks",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                Name = table.Column<string>(type: "text", nullable: false),
                Prefix = table.Column<IPNetwork>(type: "cidr", nullable: false),
                VlanId = table.Column<int>(type: "integer", nullable: true),
                Gateway = table.Column<IPAddress>(type: "inet", nullable: true),
                Notes = table.Column<string>(type: "text", nullable: true),
                SourceId = table.Column<Guid>(type: "uuid", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Networks", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "Devices",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                Status = table.Column<string>(type: "text", nullable: false),
                Owner = table.Column<string>(type: "text", nullable: true),
                PurchasedOn = table.Column<DateOnly>(type: "date", nullable: true),
                WarrantyEndsOn = table.Column<DateOnly>(type: "date", nullable: true),
                Notes = table.Column<string>(type: "text", nullable: true),
                Tags = table.Column<List<string>>(type: "text[]", nullable: false),
                ParentId = table.Column<Guid>(type: "uuid", nullable: true),
                LocationId = table.Column<Guid>(type: "uuid", nullable: true),
                CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                Discovered_Kind = table.Column<string>(type: "text", nullable: true),
                Discovered_Manufacturer = table.Column<string>(type: "text", nullable: true),
                Discovered_Model = table.Column<string>(type: "text", nullable: true),
                Discovered_Name = table.Column<string>(type: "text", nullable: true),
                Discovered_SerialNumber = table.Column<string>(type: "text", nullable: true),
                Discovered_Software = table.Column<string>(type: "text", nullable: true),
                Entered_Kind = table.Column<string>(type: "text", nullable: true),
                Entered_Manufacturer = table.Column<string>(type: "text", nullable: true),
                Entered_Model = table.Column<string>(type: "text", nullable: true),
                Entered_Name = table.Column<string>(type: "text", nullable: true),
                Entered_SerialNumber = table.Column<string>(type: "text", nullable: true),
                Entered_Software = table.Column<string>(type: "text", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Devices", x => x.Id);
                table.ForeignKey(
                    name: "FK_Devices_Devices_ParentId",
                    column: x => x.ParentId,
                    principalTable: "Devices",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.SetNull);
                table.ForeignKey(
                    name: "FK_Devices_Locations_LocationId",
                    column: x => x.LocationId,
                    principalTable: "Locations",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateTable(
            name: "Interfaces",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                DeviceId = table.Column<Guid>(type: "uuid", nullable: false),
                Name = table.Column<string>(type: "text", nullable: false),
                Kind = table.Column<string>(type: "text", nullable: false),
                Mac = table.Column<PhysicalAddress>(type: "macaddr", nullable: true),
                SpeedMbps = table.Column<int>(type: "integer", nullable: true),
                SourceId = table.Column<Guid>(type: "uuid", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Interfaces", x => x.Id);
                table.ForeignKey(
                    name: "FK_Interfaces_Devices_DeviceId",
                    column: x => x.DeviceId,
                    principalTable: "Devices",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "Addresses",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                InterfaceId = table.Column<Guid>(type: "uuid", nullable: false),
                Ip = table.Column<IPAddress>(type: "inet", nullable: false),
                Assignment = table.Column<string>(type: "text", nullable: false),
                SourceId = table.Column<Guid>(type: "uuid", nullable: true),
                LastSeenAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Addresses", x => x.Id);
                table.ForeignKey(
                    name: "FK_Addresses_Interfaces_InterfaceId",
                    column: x => x.InterfaceId,
                    principalTable: "Interfaces",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_Addresses_InterfaceId",
            table: "Addresses",
            column: "InterfaceId");

        migrationBuilder.CreateIndex(
            name: "IX_Addresses_Ip",
            table: "Addresses",
            column: "Ip");

        migrationBuilder.CreateIndex(
            name: "IX_Devices_LocationId",
            table: "Devices",
            column: "LocationId");

        migrationBuilder.CreateIndex(
            name: "IX_Devices_ParentId",
            table: "Devices",
            column: "ParentId");

        migrationBuilder.CreateIndex(
            name: "IX_Interfaces_DeviceId",
            table: "Interfaces",
            column: "DeviceId");

        migrationBuilder.CreateIndex(
            name: "IX_Interfaces_Mac",
            table: "Interfaces",
            column: "Mac");

        migrationBuilder.CreateIndex(
            name: "IX_Locations_ParentId",
            table: "Locations",
            column: "ParentId");

        migrationBuilder.CreateIndex(
            name: "IX_Networks_Prefix",
            table: "Networks",
            column: "Prefix");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "Addresses");

        migrationBuilder.DropTable(
            name: "Networks");

        migrationBuilder.DropTable(
            name: "Interfaces");

        migrationBuilder.DropTable(
            name: "Devices");

        migrationBuilder.DropTable(
            name: "Locations");
    }
}
