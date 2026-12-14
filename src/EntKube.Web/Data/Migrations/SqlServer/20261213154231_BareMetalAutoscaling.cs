using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace EntKube.Web.Data.Migrations.SqlServer
{
    /// <inheritdoc />
    public partial class BareMetalAutoscaling : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ProviderId",
                table: "BareMetalMachines",
                type: "nvarchar(100)",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "RemovalQueuedAt",
                table: "BareMetalMachines",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "AutoscaleLargest",
                table: "BareMetalClusters",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "AutoscaleSmallest",
                table: "BareMetalClusters",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "AutoscalerCertificateFingerprint",
                table: "BareMetalClusters",
                type: "nvarchar(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_BareMetalClusters_AutoscalerCertificateFingerprint",
                table: "BareMetalClusters",
                column: "AutoscalerCertificateFingerprint");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_BareMetalClusters_AutoscalerCertificateFingerprint",
                table: "BareMetalClusters");

            migrationBuilder.DropColumn(
                name: "ProviderId",
                table: "BareMetalMachines");

            migrationBuilder.DropColumn(
                name: "RemovalQueuedAt",
                table: "BareMetalMachines");

            migrationBuilder.DropColumn(
                name: "AutoscaleLargest",
                table: "BareMetalClusters");

            migrationBuilder.DropColumn(
                name: "AutoscaleSmallest",
                table: "BareMetalClusters");

            migrationBuilder.DropColumn(
                name: "AutoscalerCertificateFingerprint",
                table: "BareMetalClusters");
        }
    }
}
