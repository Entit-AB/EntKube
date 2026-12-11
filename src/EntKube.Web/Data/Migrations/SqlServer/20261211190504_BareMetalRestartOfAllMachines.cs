using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace EntKube.Web.Data.Migrations.SqlServer
{
    /// <inheritdoc />
    public partial class BareMetalRestartOfAllMachines : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "RestartQueuedAt",
                table: "BareMetalMachines",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "RestartAllNote",
                table: "BareMetalClusters",
                type: "nvarchar(2000)",
                maxLength: 2000,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "RestartAllStartedAt",
                table: "BareMetalClusters",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "RestartAllWithoutMovingWork",
                table: "BareMetalClusters",
                type: "bit",
                nullable: false,
                defaultValue: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "RestartQueuedAt",
                table: "BareMetalMachines");

            migrationBuilder.DropColumn(
                name: "RestartAllNote",
                table: "BareMetalClusters");

            migrationBuilder.DropColumn(
                name: "RestartAllStartedAt",
                table: "BareMetalClusters");

            migrationBuilder.DropColumn(
                name: "RestartAllWithoutMovingWork",
                table: "BareMetalClusters");
        }
    }
}
