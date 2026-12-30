using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Sockless.Nexus.Common.Migrations;

/// <inheritdoc />
public partial class _20261230174925_SwitchLinks : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "SwitchLinks",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                DeviceId = table.Column<Guid>(type: "uuid", nullable: false),
                SourceId = table.Column<Guid>(type: "uuid", nullable: false),
                Entity = table.Column<string>(type: "text", nullable: false),
                HomeDevice = table.Column<string>(type: "text", nullable: false),
                Part = table.Column<string>(type: "text", nullable: true),
                IsImportant = table.Column<bool>(type: "boolean", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_SwitchLinks", x => x.Id);
                table.ForeignKey(
                    name: "FK_SwitchLinks_Devices_DeviceId",
                    column: x => x.DeviceId,
                    principalTable: "Devices",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_SwitchLinks_Sources_SourceId",
                    column: x => x.SourceId,
                    principalTable: "Sources",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_SwitchLinks_DeviceId",
            table: "SwitchLinks",
            column: "DeviceId");

        migrationBuilder.CreateIndex(
            name: "IX_SwitchLinks_SourceId_Entity",
            table: "SwitchLinks",
            columns: new[] { "SourceId", "Entity" },
            unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "SwitchLinks");
    }
}
