using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Psps.Index.Migrations
{
    /// <inheritdoc />
    public partial class InitialCreate : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "api_keys",
                columns: table => new
                {
                    id = table.Column<string>(type: "TEXT", nullable: false),
                    name = table.Column<string>(type: "TEXT", nullable: false),
                    prefix = table.Column<string>(type: "TEXT", nullable: false),
                    hash = table.Column<string>(type: "TEXT", nullable: false),
                    scope = table.Column<string>(type: "TEXT", nullable: false),
                    created_at = table.Column<long>(type: "INTEGER", nullable: false),
                    last_used_at = table.Column<long>(type: "INTEGER", nullable: true),
                    revoked_at = table.Column<long>(type: "INTEGER", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_api_keys", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "partitions",
                columns: table => new
                {
                    id = table.Column<string>(type: "TEXT", nullable: false),
                    name = table.Column<string>(type: "TEXT", nullable: false),
                    provider = table.Column<string>(type: "TEXT", nullable: false),
                    root = table.Column<string>(type: "TEXT", nullable: false),
                    state = table.Column<string>(type: "TEXT", nullable: false),
                    capacity_bytes = table.Column<long>(type: "INTEGER", nullable: true),
                    capacity_override_bytes = table.Column<long>(type: "INTEGER", nullable: true),
                    used_bytes = table.Column<long>(type: "INTEGER", nullable: false),
                    reserved_bytes = table.Column<long>(type: "INTEGER", nullable: false),
                    provider_used_bytes = table.Column<long>(type: "INTEGER", nullable: true),
                    headroom_bytes = table.Column<long>(type: "INTEGER", nullable: false),
                    headroom_percent = table.Column<double>(type: "REAL", nullable: false),
                    priority = table.Column<int>(type: "INTEGER", nullable: false),
                    tags = table.Column<string>(type: "TEXT", nullable: false),
                    config_json = table.Column<string>(type: "TEXT", nullable: false),
                    health_ok = table.Column<bool>(type: "INTEGER", nullable: false),
                    health_checked_at = table.Column<long>(type: "INTEGER", nullable: true),
                    health_error = table.Column<string>(type: "TEXT", nullable: true),
                    auth_failure = table.Column<bool>(type: "INTEGER", nullable: false),
                    created_at = table.Column<long>(type: "INTEGER", nullable: false),
                    updated_at = table.Column<long>(type: "INTEGER", nullable: false),
                    drained = table.Column<bool>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_partitions", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "schema_meta",
                columns: table => new
                {
                    key = table.Column<string>(type: "TEXT", nullable: false),
                    value = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_schema_meta", x => x.key);
                });

            migrationBuilder.CreateTable(
                name: "settings",
                columns: table => new
                {
                    key = table.Column<string>(type: "TEXT", nullable: false),
                    value_json = table.Column<string>(type: "TEXT", nullable: false),
                    updated_at = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_settings", x => x.key);
                });

            migrationBuilder.CreateTable(
                name: "blobs",
                columns: table => new
                {
                    id = table.Column<string>(type: "TEXT", nullable: false),
                    sha256 = table.Column<string>(type: "TEXT", nullable: false),
                    md5 = table.Column<string>(type: "TEXT", nullable: false),
                    size = table.Column<long>(type: "INTEGER", nullable: false),
                    etag = table.Column<string>(type: "TEXT", nullable: false),
                    provider_hash_kind = table.Column<string>(type: "TEXT", nullable: true),
                    provider_hash = table.Column<string>(type: "TEXT", nullable: true),
                    partition_id = table.Column<string>(type: "TEXT", nullable: false),
                    provider_ref = table.Column<string>(type: "TEXT", nullable: false),
                    holder_node_id = table.Column<string>(type: "TEXT", nullable: false),
                    ref_count = table.Column<int>(type: "INTEGER", nullable: false),
                    created_at = table.Column<long>(type: "INTEGER", nullable: false),
                    last_verified_at = table.Column<long>(type: "INTEGER", nullable: true),
                    verify_status = table.Column<string>(type: "TEXT", nullable: false),
                    verify_detail = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_blobs", x => x.id);
                    table.ForeignKey(
                        name: "FK_blobs_partitions_partition_id",
                        column: x => x.partition_id,
                        principalTable: "partitions",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "nodes",
                columns: table => new
                {
                    id = table.Column<string>(type: "TEXT", nullable: false),
                    parent_id = table.Column<string>(type: "TEXT", nullable: true),
                    name = table.Column<string>(type: "TEXT", nullable: false),
                    kind = table.Column<int>(type: "INTEGER", nullable: false),
                    path = table.Column<string>(type: "TEXT", nullable: false, collation: "BINARY"),
                    state = table.Column<int>(type: "INTEGER", nullable: false),
                    size = table.Column<long>(type: "INTEGER", nullable: false),
                    content_type = table.Column<string>(type: "TEXT", nullable: true),
                    mtime = table.Column<long>(type: "INTEGER", nullable: false),
                    created_at = table.Column<long>(type: "INTEGER", nullable: false),
                    updated_at = table.Column<long>(type: "INTEGER", nullable: false),
                    blob_id = table.Column<string>(type: "TEXT", nullable: true),
                    is_canonical = table.Column<bool>(type: "INTEGER", nullable: false),
                    user_meta_json = table.Column<string>(type: "TEXT", nullable: true),
                    trashed_at = table.Column<long>(type: "INTEGER", nullable: true),
                    trash_original_path = table.Column<string>(type: "TEXT", nullable: true),
                    trash_reason = table.Column<string>(type: "TEXT", nullable: true),
                    trash_provider_ref = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_nodes", x => x.id);
                    table.ForeignKey(
                        name: "FK_nodes_blobs_blob_id",
                        column: x => x.blob_id,
                        principalTable: "blobs",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_nodes_nodes_parent_id",
                        column: x => x.parent_id,
                        principalTable: "nodes",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_api_keys_prefix",
                table: "api_keys",
                column: "prefix");

            migrationBuilder.CreateIndex(
                name: "IX_blobs_holder_node_id",
                table: "blobs",
                column: "holder_node_id");

            migrationBuilder.CreateIndex(
                name: "ix_blobs_partition_id",
                table: "blobs",
                column: "partition_id");

            migrationBuilder.CreateIndex(
                name: "ix_blobs_sha256_size",
                table: "blobs",
                columns: new[] { "sha256", "size" });

            migrationBuilder.CreateIndex(
                name: "ix_blobs_verify_status",
                table: "blobs",
                column: "verify_status");

            migrationBuilder.CreateIndex(
                name: "ix_nodes_blob_id",
                table: "nodes",
                column: "blob_id");

            migrationBuilder.CreateIndex(
                name: "ix_nodes_parent_id_name_live",
                table: "nodes",
                columns: new[] { "parent_id", "name" },
                unique: true,
                filter: "state = 0");

            migrationBuilder.CreateIndex(
                name: "ix_nodes_path_live",
                table: "nodes",
                column: "path",
                unique: true,
                filter: "state = 0");

            migrationBuilder.CreateIndex(
                name: "ix_nodes_state_trashed_at",
                table: "nodes",
                columns: new[] { "state", "trashed_at" });

            migrationBuilder.CreateIndex(
                name: "ix_partitions_name",
                table: "partitions",
                column: "name",
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "FK_blobs_nodes_holder_node_id",
                table: "blobs",
                column: "holder_node_id",
                principalTable: "nodes",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_blobs_nodes_holder_node_id",
                table: "blobs");

            migrationBuilder.DropTable(
                name: "api_keys");

            migrationBuilder.DropTable(
                name: "schema_meta");

            migrationBuilder.DropTable(
                name: "settings");

            migrationBuilder.DropTable(
                name: "nodes");

            migrationBuilder.DropTable(
                name: "blobs");

            migrationBuilder.DropTable(
                name: "partitions");
        }
    }
}
