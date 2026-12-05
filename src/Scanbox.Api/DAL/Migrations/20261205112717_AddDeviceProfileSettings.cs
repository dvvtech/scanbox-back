using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Scanbox.Api.DAL.Migrations;

/// <inheritdoc />
public partial class _20261205112717_AddDeviceProfileSettings : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "DeviceName",
            table: "devices",
            type: "character varying(40)",
            maxLength: 40,
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "ScanDurationSeconds",
            table: "devices",
            type: "integer",
            nullable: false,
            defaultValue: 5);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "DeviceName",
            table: "devices");

        migrationBuilder.DropColumn(
            name: "ScanDurationSeconds",
            table: "devices");
    }
}
