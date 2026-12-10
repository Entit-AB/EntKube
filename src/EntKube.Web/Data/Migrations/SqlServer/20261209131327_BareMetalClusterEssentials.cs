using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace EntKube.Web.Data.Migrations.SqlServer
{
    /// <inheritdoc />
    public partial class BareMetalClusterEssentials : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "EssentialsStartedAt",
                table: "BareMetalClusters",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ServiceAddresses",
                table: "BareMetalClusters",
                type: "nvarchar(100)",
                maxLength: 100,
                nullable: true);

            // A cluster that exists already was created before anybody could choose volumes with
            // it: it has none planned. EF proposed an empty string, which is not one of the
            // choices, and every existing row would have failed to load.

            migrationBuilder.AddColumn<string>(
                name: "Volumes",
                table: "BareMetalClusters",
                type: "nvarchar(20)",
                maxLength: 20,
                nullable: false,
                defaultValue: "None");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "EssentialsStartedAt",
                table: "BareMetalClusters");

            migrationBuilder.DropColumn(
                name: "ServiceAddresses",
                table: "BareMetalClusters");

            migrationBuilder.DropColumn(
                name: "Volumes",
                table: "BareMetalClusters");
        }
    }
}
