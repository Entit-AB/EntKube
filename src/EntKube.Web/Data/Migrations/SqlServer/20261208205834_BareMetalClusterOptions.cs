using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace EntKube.Web.Data.Migrations.SqlServer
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
                type: "nvarchar(500)",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "SshPort",
                table: "BareMetalClusters",
                type: "int",
                nullable: false,
                defaultValue: 22);

            migrationBuilder.AddColumn<string>(
                name: "SshUser",
                table: "BareMetalClusters",
                type: "nvarchar(100)",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "WorkloadsOnControlPlanes",
                table: "BareMetalClusters",
                type: "bit",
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
