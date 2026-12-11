using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace EntKube.Web.Data.Migrations.Postgres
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
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "KubeletCertificateExpiresAt",
                table: "BareMetalMachines",
                type: "timestamp with time zone",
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
