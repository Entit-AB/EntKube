using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace EntKube.Web.Data.Migrations.Postgres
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
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    BareMetalClusterId = table.Column<Guid>(type: "uuid", nullable: false),
                    Name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    Endpoint = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: false),
                    SystemPath = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: false),
                    CertificateFingerprint = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    CredentialSecretId = table.Column<Guid>(type: "uuid", nullable: false),
                    MachineUuid = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    MachineSerial = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    State = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    StateSeenAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    LastError = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    SwitchedOnForGrowthAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    SwitchOffSince = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    SetAsideAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    MachineId = table.Column<Guid>(type: "uuid", nullable: true),
                    AddedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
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
                name: "IX_BareMetalPowerSwitches_BareMetalClusterId_Endpoint_SystemPa~",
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
