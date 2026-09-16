using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Psps.Index.Migrations
{
    /// <inheritdoc />
    public partial class M8Migration : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "result_json",
                table: "jobs",
                type: "TEXT",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "index_snapshots",
                columns: table => new
                {
                    id = table.Column<string>(type: "TEXT", nullable: false),
                    partition_id = table.Column<string>(type: "TEXT", nullable: false),
                    name = table.Column<string>(type: "TEXT", nullable: false),
                    provider_ref = table.Column<string>(type: "TEXT", nullable: false),
                    size = table.Column<long>(type: "INTEGER", nullable: false),
                    created_at = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_index_snapshots", x => x.id);
                    table.ForeignKey(
                        name: "FK_index_snapshots_partitions_partition_id",
                        column: x => x.partition_id,
                        principalTable: "partitions",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "rebalance_plans",
                columns: table => new
                {
                    id = table.Column<string>(type: "TEXT", nullable: false),
                    mode = table.Column<string>(type: "TEXT", nullable: false),
                    moves_json = table.Column<string>(type: "TEXT", nullable: false),
                    created_at = table.Column<long>(type: "INTEGER", nullable: false),
                    expires_at = table.Column<long>(type: "INTEGER", nullable: false),
                    applied_job_id = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_rebalance_plans", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "ix_index_snapshots_partition_id_created_at",
                table: "index_snapshots",
                columns: new[] { "partition_id", "created_at" });

            migrationBuilder.CreateIndex(
                name: "ix_rebalance_plans_expires_at",
                table: "rebalance_plans",
                column: "expires_at");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "index_snapshots");

            migrationBuilder.DropTable(
                name: "rebalance_plans");

            migrationBuilder.DropColumn(
                name: "result_json",
                table: "jobs");
        }
    }
}
