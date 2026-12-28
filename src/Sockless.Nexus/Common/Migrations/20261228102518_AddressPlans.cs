using System;
using System.Net;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Sockless.Nexus.Common.Migrations;

/// <inheritdoc />
public partial class _20261228102518_AddressPlans : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AlterColumn<IPNetwork>(
            name: "Prefix",
            table: "Networks",
            type: "cidr",
            nullable: true,
            oldClrType: typeof(IPNetwork),
            oldType: "cidr");

        migrationBuilder.CreateTable(
            name: "Ranges",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                NetworkId = table.Column<Guid>(type: "uuid", nullable: false),
                First = table.Column<IPAddress>(type: "inet", nullable: false),
                Last = table.Column<IPAddress>(type: "inet", nullable: false),
                Kind = table.Column<string>(type: "text", nullable: false),
                Name = table.Column<string>(type: "text", nullable: true),
                Notes = table.Column<string>(type: "text", nullable: true),
                SourceId = table.Column<Guid>(type: "uuid", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Ranges", x => x.Id);
                table.ForeignKey(
                    name: "FK_Ranges_Networks_NetworkId",
                    column: x => x.NetworkId,
                    principalTable: "Networks",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_Ranges_Sources_SourceId",
                    column: x => x.SourceId,
                    principalTable: "Sources",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_Ranges_NetworkId",
            table: "Ranges",
            column: "NetworkId");

        migrationBuilder.CreateIndex(
            name: "IX_Ranges_SourceId",
            table: "Ranges",
            column: "SourceId");

        // From now on, a switch also brings the devices behind its ports. The first time, those are not new.
        migrationBuilder.Sql("""UPDATE "Sources" SET "SettledAt" = NULL WHERE "Kind" = 'Juniper';""");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "Ranges");

        migrationBuilder.Sql("""DELETE FROM "Networks" WHERE "Prefix" IS NULL;""");

        migrationBuilder.AlterColumn<IPNetwork>(
            name: "Prefix",
            table: "Networks",
            type: "cidr",
            nullable: false,
            defaultValue: new System.Net.IPNetwork(System.Net.IPAddress.Parse("0.0.0.0"), 0),
            oldClrType: typeof(IPNetwork),
            oldType: "cidr",
            oldNullable: true);
    }
}
