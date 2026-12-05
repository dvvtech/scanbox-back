using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Scanbox.Api.DAL.Migrations;

/// <inheritdoc />
public partial class _20261205114731_DefaultDeviceName : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AlterColumn<string>(
            name: "DeviceName",
            table: "devices",
            type: "character varying(40)",
            maxLength: 40,
            nullable: true,
            defaultValue: "ScanBox",
            oldClrType: typeof(string),
            oldType: "character varying(40)",
            oldMaxLength: 40,
            oldNullable: true);

        migrationBuilder.Sql(
            "UPDATE devices SET \"DeviceName\" = 'ScanBox' WHERE \"DeviceName\" IS NULL OR \"DeviceName\" = '';");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AlterColumn<string>(
            name: "DeviceName",
            table: "devices",
            type: "character varying(40)",
            maxLength: 40,
            nullable: true,
            oldClrType: typeof(string),
            oldType: "character varying(40)",
            oldMaxLength: 40,
            oldNullable: true,
            oldDefaultValue: "ScanBox");
    }
}
