using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace EntKube.Web.Data.Migrations.Postgres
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
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "RestartAllNote",
                table: "BareMetalClusters",
                type: "character varying(2000)",
                maxLength: 2000,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "RestartAllStartedAt",
                table: "BareMetalClusters",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "RestartAllWithoutMovingWork",
                table: "BareMetalClusters",
                type: "boolean",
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
