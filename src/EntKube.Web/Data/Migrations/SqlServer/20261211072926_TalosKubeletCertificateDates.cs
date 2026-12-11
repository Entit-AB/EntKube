using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace EntKube.Web.Data.Migrations.SqlServer
{
    /// <inheritdoc />
    public partial class TalosKubeletCertificateDates : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "KubeletCertificateCheckedAt",
                table: "BareMetalMachines",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "KubeletCertificateExpiresAt",
                table: "BareMetalMachines",
                type: "datetime2",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "KubeletCertificateCheckedAt",
                table: "BareMetalMachines");

            migrationBuilder.DropColumn(
                name: "KubeletCertificateExpiresAt",
                table: "BareMetalMachines");
        }
    }
}
