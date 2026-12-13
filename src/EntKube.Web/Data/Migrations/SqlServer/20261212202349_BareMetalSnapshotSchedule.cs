using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace EntKube.Web.Data.Migrations.SqlServer
{
    /// <inheritdoc />
    public partial class BareMetalSnapshotSchedule : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "SnapshotEveryHours",
                table: "BareMetalClusters",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "SnapshotKeepDays",
                table: "BareMetalClusters",
                type: "int",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "SnapshotEveryHours",
                table: "BareMetalClusters");

            migrationBuilder.DropColumn(
                name: "SnapshotKeepDays",
                table: "BareMetalClusters");
        }
    }
}
