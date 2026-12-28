using System;
using System.Collections.Generic;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Sockless.Nexus.Common.Migrations;

/// <inheritdoc />
public partial class _20261228184615_Software : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "WorkAskedAt",
            table: "Agents",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.CreateTable(
            name: "Findings",
            columns: table => new
            {
                SourceId = table.Column<Guid>(type: "uuid", nullable: false),
                Cve = table.Column<string>(type: "text", nullable: false),
                Package = table.Column<string>(type: "text", nullable: false),
                Installed = table.Column<string>(type: "text", nullable: false),
                Fixed = table.Column<string>(type: "text", nullable: true),
                Severity = table.Column<string>(type: "text", nullable: false),
                IsExploited = table.Column<bool>(type: "boolean", nullable: false),
                Summary = table.Column<string>(type: "text", nullable: false),
                FoundAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Findings", x => new { x.SourceId, x.Cve, x.Package });
                table.ForeignKey(
                    name: "FK_Findings_Sources_SourceId",
                    column: x => x.SourceId,
                    principalTable: "Sources",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "KnownVulnerabilities",
            columns: table => new
            {
                Id = table.Column<long>(type: "bigint", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                Feed = table.Column<string>(type: "text", nullable: false),
                Package = table.Column<string>(type: "text", nullable: false),
                Cve = table.Column<string>(type: "text", nullable: false),
                Fixed = table.Column<string>(type: "text", nullable: true),
                Severity = table.Column<string>(type: "text", nullable: false),
                Summary = table.Column<string>(type: "text", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_KnownVulnerabilities", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "Machines",
            columns: table => new
            {
                SourceId = table.Column<Guid>(type: "uuid", nullable: false),
                Hash = table.Column<string>(type: "text", nullable: false),
                System = table.Column<string>(type: "text", nullable: false),
                Release = table.Column<string>(type: "text", nullable: false),
                IsServer = table.Column<bool>(type: "boolean", nullable: false),
                CheckedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                RestartNeeded = table.Column<bool>(type: "boolean", nullable: false),
                ReadAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Machines", x => x.SourceId);
                table.ForeignKey(
                    name: "FK_Machines_Sources_SourceId",
                    column: x => x.SourceId,
                    principalTable: "Sources",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "Software",
            columns: table => new
            {
                Id = table.Column<long>(type: "bigint", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                SourceId = table.Column<Guid>(type: "uuid", nullable: false),
                ItemId = table.Column<string>(type: "text", nullable: false),
                Form = table.Column<string>(type: "text", nullable: false),
                Name = table.Column<string>(type: "text", nullable: false),
                Version = table.Column<string>(type: "text", nullable: true),
                Source = table.Column<string>(type: "text", nullable: true),
                SourceVersion = table.Column<string>(type: "text", nullable: true),
                Available = table.Column<string>(type: "text", nullable: true),
                IsSecurity = table.Column<bool>(type: "boolean", nullable: false),
                IsManaged = table.Column<bool>(type: "boolean", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Software", x => x.Id);
                table.ForeignKey(
                    name: "FK_Software_Sources_SourceId",
                    column: x => x.SourceId,
                    principalTable: "Sources",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "UpdateRules",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                Name = table.Column<string>(type: "text", nullable: false),
                Machines = table.Column<List<Guid>>(type: "uuid[]", nullable: false),
                SecurityOnly = table.Column<bool>(type: "boolean", nullable: false),
                Days = table.Column<string[]>(type: "text[]", nullable: false),
                StartsAt = table.Column<TimeOnly>(type: "time without time zone", nullable: false),
                Hours = table.Column<int>(type: "integer", nullable: false),
                MayRestart = table.Column<bool>(type: "boolean", nullable: false),
                ConfirmedBy = table.Column<string>(type: "text", nullable: true),
                ConfirmedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_UpdateRules", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "VulnerabilityFeeds",
            columns: table => new
            {
                Name = table.Column<string>(type: "text", nullable: false),
                Items = table.Column<List<string>>(type: "text[]", nullable: false),
                ReadAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                TriedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                Problem = table.Column<string>(type: "text", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_VulnerabilityFeeds", x => x.Name);
            });

        migrationBuilder.CreateTable(
            name: "SoftwareJobs",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                SourceId = table.Column<Guid>(type: "uuid", nullable: true),
                DeviceId = table.Column<Guid>(type: "uuid", nullable: true),
                Machine = table.Column<string>(type: "text", nullable: false),
                Action = table.Column<string>(type: "text", nullable: false),
                Targets = table.Column<string>(type: "jsonb", nullable: false),
                SecurityOnly = table.Column<bool>(type: "boolean", nullable: false),
                MayRestart = table.Column<bool>(type: "boolean", nullable: false),
                RuleId = table.Column<Guid>(type: "uuid", nullable: true),
                WindowStart = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                Until = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                By = table.Column<string>(type: "text", nullable: false),
                State = table.Column<string>(type: "text", nullable: false),
                Changes = table.Column<string>(type: "jsonb", nullable: false),
                Notes = table.Column<string>(type: "jsonb", nullable: false),
                Message = table.Column<string>(type: "text", nullable: true),
                Restarted = table.Column<bool>(type: "boolean", nullable: false),
                AskedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                PlannedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                ConfirmedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                StartedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                EndedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_SoftwareJobs", x => x.Id);
                table.ForeignKey(
                    name: "FK_SoftwareJobs_Devices_DeviceId",
                    column: x => x.DeviceId,
                    principalTable: "Devices",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.SetNull);
                table.ForeignKey(
                    name: "FK_SoftwareJobs_Sources_SourceId",
                    column: x => x.SourceId,
                    principalTable: "Sources",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.SetNull);
                table.ForeignKey(
                    name: "FK_SoftwareJobs_UpdateRules_RuleId",
                    column: x => x.RuleId,
                    principalTable: "UpdateRules",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.SetNull);
            });

        migrationBuilder.CreateIndex(
            name: "IX_KnownVulnerabilities_Feed_Package",
            table: "KnownVulnerabilities",
            columns: new[] { "Feed", "Package" });

        migrationBuilder.CreateIndex(
            name: "IX_Software_SourceId_Form_ItemId",
            table: "Software",
            columns: new[] { "SourceId", "Form", "ItemId" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_SoftwareJobs_DeviceId",
            table: "SoftwareJobs",
            column: "DeviceId");

        migrationBuilder.CreateIndex(
            name: "IX_SoftwareJobs_RuleId",
            table: "SoftwareJobs",
            column: "RuleId");

        migrationBuilder.CreateIndex(
            name: "IX_SoftwareJobs_SourceId_AskedAt",
            table: "SoftwareJobs",
            columns: new[] { "SourceId", "AskedAt" });

        migrationBuilder.CreateIndex(
            name: "IX_SoftwareJobs_SourceId_RuleId_WindowStart",
            table: "SoftwareJobs",
            columns: new[] { "SourceId", "RuleId", "WindowStart" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_SoftwareJobs_State",
            table: "SoftwareJobs",
            column: "State");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "Findings");

        migrationBuilder.DropTable(
            name: "KnownVulnerabilities");

        migrationBuilder.DropTable(
            name: "Machines");

        migrationBuilder.DropTable(
            name: "Software");

        migrationBuilder.DropTable(
            name: "SoftwareJobs");

        migrationBuilder.DropTable(
            name: "VulnerabilityFeeds");

        migrationBuilder.DropTable(
            name: "UpdateRules");

        migrationBuilder.DropColumn(
            name: "WorkAskedAt",
            table: "Agents");
    }
}
