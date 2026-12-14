using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace EntKube.Web.Data.Migrations.SqlServer
{
    /// <inheritdoc />
    public partial class BareMetalPowerSwitches : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "BareMetalPowerSwitches",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    BareMetalClusterId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Name = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    Endpoint = table.Column<string>(type: "nvarchar(300)", maxLength: 300, nullable: false),
                    SystemPath = table.Column<string>(type: "nvarchar(300)", maxLength: 300, nullable: false),
                    CertificateFingerprint = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    CredentialSecretId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    MachineUuid = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    MachineSerial = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    State = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false),
                    StateSeenAt = table.Column<DateTime>(type: "datetime2", nullable: true),
                    LastError = table.Column<string>(type: "nvarchar(2000)", maxLength: 2000, nullable: true),
                    SwitchedOnForGrowthAt = table.Column<DateTime>(type: "datetime2", nullable: true),
                    SwitchOffSince = table.Column<DateTime>(type: "datetime2", nullable: true),
                    SetAsideAt = table.Column<DateTime>(type: "datetime2", nullable: true),
                    MachineId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    AddedAt = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_BareMetalPowerSwitches", x => x.Id);
                    table.ForeignKey(
                        name: "FK_BareMetalPowerSwitches_BareMetalClusters_BareMetalClusterId",
                        column: x => x.BareMetalClusterId,
                        principalTable: "BareMetalClusters",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_BareMetalPowerSwitches_BareMetalClusterId_Endpoint_SystemPath",
                table: "BareMetalPowerSwitches",
                columns: new[] { "BareMetalClusterId", "Endpoint", "SystemPath" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "BareMetalPowerSwitches");
        }
    }
}
