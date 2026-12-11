using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace EntKube.Web.Data.Migrations.Sqlite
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
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "RestartAllNote",
                table: "BareMetalClusters",
                type: "TEXT",
                maxLength: 2000,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "RestartAllStartedAt",
                table: "BareMetalClusters",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "RestartAllWithoutMovingWork",
                table: "BareMetalClusters",
                type: "INTEGER",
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
