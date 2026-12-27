using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace EntKube.Web.Data.Migrations.Sqlite
{
    /// <summary>
    /// A routing rule that drops alerts sends them nowhere, so it has no channel. On SQLite such a
    /// rule could not be saved: <c>AlertRoutingRules.ChannelId</c> still refused to be empty.
    ///
    /// <para>The migration that let it be empty, <c>AddAlertRoutingSuppression</c>, is one EF cannot
    /// see on SQLite (docs/migrations-defect.md): it has neither a Designer file nor the attributes
    /// inline, so it never ran. <c>AddClusterServers</c> later added the two columns that migration
    /// also made, but not this change. Postgres and SQL Server see the migration and ran it, so this
    /// one is SQLite's alone.</para>
    ///
    /// <para>⚠️ Not done by making <c>AddAlertRoutingSuppression</c> visible: an install that already
    /// has its two columns, from <c>AddClusterServers</c>, would then add them again and stop at
    /// startup.</para>
    /// </summary>
    public partial class MakeRoutingRuleChannelOptionalOnSqlite : Migration
    {
        /// <summary>
        /// SQLite cannot change a column in place, so EF rebuilds the table from this migration's
        /// model and copies every rule across. Every column that model names exists by now, which
        /// is what makes the copy safe — the rebuild <c>AddClusterServers</c> warns about failed
        /// because two of them did not. A database whose column already allows empty values is
        /// rebuilt into the same shape.
        ///
        /// <para>⚠️ The new table's shape comes from the Designer's model, not from the arguments
        /// below: with <c>nullable: false</c> written here the column still comes out optional,
        /// which was tried. What makes EF rebuild is that an alter is asked for at all.</para>
        /// </summary>
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<Guid>(
                name: "ChannelId",
                table: "AlertRoutingRules",
                type: "TEXT",
                nullable: true,
                oldClrType: typeof(Guid),
                oldType: "TEXT");
        }

        /// <summary>
        /// Left as it is. Insisting on a channel again would refuse every rule that drops alerts,
        /// and the only way back to that shape is deleting them.
        /// </summary>
        protected override void Down(MigrationBuilder migrationBuilder)
        {
        }
    }
}
