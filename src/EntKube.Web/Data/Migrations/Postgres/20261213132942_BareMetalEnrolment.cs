using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace EntKube.Web.Data.Migrations.Postgres
{
    /// <inheritdoc />
    public partial class BareMetalEnrolment : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "EnrolmentKeyFingerprint",
                table: "BareMetalClusters",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "BareMetalWaitingMachines",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    BareMetalClusterId = table.Column<Guid>(type: "uuid", nullable: false),
                    Identity = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Uuid = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    Serial = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    Mac = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    Address = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    FirstAskedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    LastAskedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    AcceptedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    AcceptedFromAddress = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    HandedOutAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    MachineId = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_BareMetalWaitingMachines", x => x.Id);
                    table.ForeignKey(
                        name: "FK_BareMetalWaitingMachines_BareMetalClusters_BareMetalCluster~",
                        column: x => x.BareMetalClusterId,
                        principalTable: "BareMetalClusters",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_BareMetalClusters_EnrolmentKeyFingerprint",
                table: "BareMetalClusters",
                column: "EnrolmentKeyFingerprint");

            migrationBuilder.CreateIndex(
                name: "IX_BareMetalWaitingMachines_BareMetalClusterId_Identity",
                table: "BareMetalWaitingMachines",
                columns: new[] { "BareMetalClusterId", "Identity" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "BareMetalWaitingMachines");

            migrationBuilder.DropIndex(
                name: "IX_BareMetalClusters_EnrolmentKeyFingerprint",
                table: "BareMetalClusters");

            migrationBuilder.DropColumn(
                name: "EnrolmentKeyFingerprint",
                table: "BareMetalClusters");
        }
    }
}
