using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace EntKube.Web.Data.Migrations.Postgres
{
    /// <inheritdoc />
    public partial class AddBareMetalClusters : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "BareMetalClusters",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    ClusterId = table.Column<Guid>(type: "uuid", nullable: false),
                    Base = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    Endpoint = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    KubernetesVersion = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    IntendedControlPlanes = table.Column<int>(type: "integer", nullable: false),
                    InstallDisk = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    RegistryMirrors = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: true),
                    SnapshotStorageLinkId = table.Column<Guid>(type: "uuid", nullable: true),
                    ChangeInProgress = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    ChangeStartedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_BareMetalClusters", x => x.Id);
                    table.ForeignKey(
                        name: "FK_BareMetalClusters_KubernetesClusters_ClusterId",
                        column: x => x.ClusterId,
                        principalTable: "KubernetesClusters",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "BareMetalMachines",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    BareMetalClusterId = table.Column<Guid>(type: "uuid", nullable: false),
                    Address = table.Column<string>(type: "character varying(253)", maxLength: 253, nullable: false),
                    Role = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    State = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    NodeName = table.Column<string>(type: "character varying(253)", maxLength: 253, nullable: true),
                    Fingerprint = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    LastError = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    AddedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_BareMetalMachines", x => x.Id);
                    table.ForeignKey(
                        name: "FK_BareMetalMachines_BareMetalClusters_BareMetalClusterId",
                        column: x => x.BareMetalClusterId,
                        principalTable: "BareMetalClusters",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "EtcdSnapshots",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    BareMetalClusterId = table.Column<Guid>(type: "uuid", nullable: false),
                    TakenAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Reason = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    StorageLinkId = table.Column<Guid>(type: "uuid", nullable: false),
                    ObjectKey = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    SizeBytes = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_EtcdSnapshots", x => x.Id);
                    table.ForeignKey(
                        name: "FK_EtcdSnapshots_BareMetalClusters_BareMetalClusterId",
                        column: x => x.BareMetalClusterId,
                        principalTable: "BareMetalClusters",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_BareMetalClusters_ClusterId",
                table: "BareMetalClusters",
                column: "ClusterId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_BareMetalClusters_TenantId",
                table: "BareMetalClusters",
                column: "TenantId");

            migrationBuilder.CreateIndex(
                name: "IX_BareMetalMachines_BareMetalClusterId_Address",
                table: "BareMetalMachines",
                columns: new[] { "BareMetalClusterId", "Address" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_EtcdSnapshots_BareMetalClusterId_TakenAt",
                table: "EtcdSnapshots",
                columns: new[] { "BareMetalClusterId", "TakenAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "BareMetalMachines");

            migrationBuilder.DropTable(
                name: "EtcdSnapshots");

            migrationBuilder.DropTable(
                name: "BareMetalClusters");
        }
    }
}
