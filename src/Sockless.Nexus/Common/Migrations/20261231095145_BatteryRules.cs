using System;
using System.Collections.Generic;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Sockless.Nexus.Common.Migrations;

/// <inheritdoc />
public partial class _20261231095145_BatteryRules : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<Guid>(
            name: "BatteryRuleId",
            table: "SoftwareJobs",
            type: "uuid",
            nullable: true);

        migrationBuilder.CreateTable(
            name: "BatteryRules",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                DeviceId = table.Column<Guid>(type: "uuid", nullable: false),
                SourceId = table.Column<Guid>(type: "uuid", nullable: false),
                Machines = table.Column<List<Guid>>(type: "uuid[]", nullable: false),
                Charge = table.Column<int>(type: "integer", nullable: true),
                Minutes = table.Column<int>(type: "integer", nullable: true),
                ConfirmedBy = table.Column<string>(type: "text", nullable: true),
                ConfirmedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                StartedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_BatteryRules", x => x.Id);
                table.ForeignKey(
                    name: "FK_BatteryRules_Devices_DeviceId",
                    column: x => x.DeviceId,
                    principalTable: "Devices",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_SoftwareJobs_BatteryRuleId",
            table: "SoftwareJobs",
            column: "BatteryRuleId");

        migrationBuilder.CreateIndex(
            name: "IX_BatteryRules_DeviceId",
            table: "BatteryRules",
            column: "DeviceId",
            unique: true);

        migrationBuilder.AddForeignKey(
            name: "FK_SoftwareJobs_BatteryRules_BatteryRuleId",
            table: "SoftwareJobs",
            column: "BatteryRuleId",
            principalTable: "BatteryRules",
            principalColumn: "Id",
            onDelete: ReferentialAction.SetNull);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropForeignKey(
            name: "FK_SoftwareJobs_BatteryRules_BatteryRuleId",
            table: "SoftwareJobs");

        migrationBuilder.DropTable(
            name: "BatteryRules");

        migrationBuilder.DropIndex(
            name: "IX_SoftwareJobs_BatteryRuleId",
            table: "SoftwareJobs");

        migrationBuilder.DropColumn(
            name: "BatteryRuleId",
            table: "SoftwareJobs");
    }
}
