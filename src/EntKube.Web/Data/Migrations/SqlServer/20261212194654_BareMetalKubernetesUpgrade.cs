using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace EntKube.Web.Data.Migrations.SqlServer
{
    /// <inheritdoc />
    public partial class BareMetalKubernetesUpgrade : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "KubernetesUpgradeNote",
                table: "BareMetalClusters",
                type: "nvarchar(2000)",
                maxLength: 2000,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "KubernetesUpgradeStartedAt",
                table: "BareMetalClusters",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "KubernetesUpgradeTo",
                table: "BareMetalClusters",
                type: "nvarchar(20)",
                maxLength: 20,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "KubernetesUpgradeWithoutMovingWork",
                table: "BareMetalClusters",
                type: "bit",
                nullable: false,
                defaultValue: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "KubernetesUpgradeNote",
                table: "BareMetalClusters");

            migrationBuilder.DropColumn(
                name: "KubernetesUpgradeStartedAt",
                table: "BareMetalClusters");

            migrationBuilder.DropColumn(
                name: "KubernetesUpgradeTo",
                table: "BareMetalClusters");

            migrationBuilder.DropColumn(
                name: "KubernetesUpgradeWithoutMovingWork",
                table: "BareMetalClusters");
        }
    }
}
