using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace EntKube.Web.Data.Migrations.SqlServer
{
    /// <inheritdoc />
    public partial class BareMetalOsPatches : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "OsPackageListsFrom",
                table: "BareMetalMachines",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "OsPatchesCheckedAt",
                table: "BareMetalMachines",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "OsPatchesWaiting",
                table: "BareMetalMachines",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "OsRestartNeeded",
                table: "BareMetalMachines",
                type: "bit",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "OsSecurityPatchesWaiting",
                table: "BareMetalMachines",
                type: "int",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "OsPackageListsFrom",
                table: "BareMetalMachines");

            migrationBuilder.DropColumn(
                name: "OsPatchesCheckedAt",
                table: "BareMetalMachines");

            migrationBuilder.DropColumn(
                name: "OsPatchesWaiting",
                table: "BareMetalMachines");

            migrationBuilder.DropColumn(
                name: "OsRestartNeeded",
                table: "BareMetalMachines");

            migrationBuilder.DropColumn(
                name: "OsSecurityPatchesWaiting",
                table: "BareMetalMachines");
        }
    }
}
