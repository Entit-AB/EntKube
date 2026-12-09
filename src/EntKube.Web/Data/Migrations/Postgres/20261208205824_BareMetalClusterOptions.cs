using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace EntKube.Web.Data.Migrations.Postgres
{
    /// <inheritdoc />
    public partial class BareMetalClusterOptions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "InstallImage",
                table: "BareMetalClusters",
                type: "character varying(500)",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "SshPort",
                table: "BareMetalClusters",
                type: "integer",
                nullable: false,
                defaultValue: 22);

            migrationBuilder.AddColumn<string>(
                name: "SshUser",
                table: "BareMetalClusters",
                type: "character varying(100)",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "WorkloadsOnControlPlanes",
                table: "BareMetalClusters",
                type: "boolean",
                nullable: false,
                defaultValue: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "InstallImage",
                table: "BareMetalClusters");

            migrationBuilder.DropColumn(
                name: "SshPort",
                table: "BareMetalClusters");

            migrationBuilder.DropColumn(
                name: "SshUser",
                table: "BareMetalClusters");

            migrationBuilder.DropColumn(
                name: "WorkloadsOnControlPlanes",
                table: "BareMetalClusters");
        }
    }
}
