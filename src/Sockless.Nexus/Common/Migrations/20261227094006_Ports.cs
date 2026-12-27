using System.Collections.Generic;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Sockless.Nexus.Common.Migrations;

/// <inheritdoc />
public partial class _20261227094006_Ports : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "Description",
            table: "Interfaces",
            type: "text",
            nullable: true);

        migrationBuilder.AddColumn<bool>(
            name: "IsEnabled",
            table: "Interfaces",
            type: "boolean",
            nullable: true);

        migrationBuilder.AddColumn<bool>(
            name: "IsUp",
            table: "Interfaces",
            type: "boolean",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "Poe",
            table: "Interfaces",
            type: "text",
            nullable: true);

        migrationBuilder.AddColumn<List<int>>(
            name: "TaggedVlans",
            table: "Interfaces",
            type: "integer[]",
            nullable: false, defaultValueSql: "'{}'");

        migrationBuilder.AddColumn<int>(
            name: "UntaggedVlan",
            table: "Interfaces",
            type: "integer",
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "Description",
            table: "Interfaces");

        migrationBuilder.DropColumn(
            name: "IsEnabled",
            table: "Interfaces");

        migrationBuilder.DropColumn(
            name: "IsUp",
            table: "Interfaces");

        migrationBuilder.DropColumn(
            name: "Poe",
            table: "Interfaces");

        migrationBuilder.DropColumn(
            name: "TaggedVlans",
            table: "Interfaces");

        migrationBuilder.DropColumn(
            name: "UntaggedVlan",
            table: "Interfaces");
    }
}
