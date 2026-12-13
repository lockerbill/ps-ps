using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Psps.Index.Migrations
{
    /// <inheritdoc />
    public partial class M3Uploads : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "uploads",
                columns: table => new
                {
                    id = table.Column<string>(type: "TEXT", nullable: false),
                    kind = table.Column<string>(type: "TEXT", nullable: false),
                    path = table.Column<string>(type: "TEXT", nullable: false),
                    partition_id = table.Column<string>(type: "TEXT", nullable: false),
                    declared_size = table.Column<long>(type: "INTEGER", nullable: true),
                    expected_sha256 = table.Column<string>(type: "TEXT", nullable: true),
                    content_type = table.Column<string>(type: "TEXT", nullable: true),
                    mtime = table.Column<long>(type: "INTEGER", nullable: true),
                    user_meta_json = table.Column<string>(type: "TEXT", nullable: true),
                    part_size = table.Column<long>(type: "INTEGER", nullable: false),
                    next_part = table.Column<int>(type: "INTEGER", nullable: false),
                    bytes_received = table.Column<long>(type: "INTEGER", nullable: false),
                    hash_state = table.Column<byte[]>(type: "BLOB", nullable: false),
                    provider_session_json = table.Column<string>(type: "TEXT", nullable: false),
                    overwrite = table.Column<bool>(type: "INTEGER", nullable: false),
                    api_key_id = table.Column<string>(type: "TEXT", nullable: false),
                    s3_upload_id = table.Column<string>(type: "TEXT", nullable: true),
                    temp_path = table.Column<string>(type: "TEXT", nullable: false),
                    reservation_id = table.Column<string>(type: "TEXT", nullable: true),
                    created_at = table.Column<long>(type: "INTEGER", nullable: false),
                    last_activity_at = table.Column<long>(type: "INTEGER", nullable: false),
                    expires_at = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_uploads", x => x.id);
                    table.ForeignKey(
                        name: "FK_uploads_partitions_partition_id",
                        column: x => x.partition_id,
                        principalTable: "partitions",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "upload_parts",
                columns: table => new
                {
                    upload_id = table.Column<string>(type: "TEXT", nullable: false),
                    part_number = table.Column<int>(type: "INTEGER", nullable: false),
                    size = table.Column<long>(type: "INTEGER", nullable: false),
                    md5 = table.Column<string>(type: "TEXT", nullable: false),
                    status = table.Column<string>(type: "TEXT", nullable: false),
                    buffer_file = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_upload_parts", x => new { x.upload_id, x.part_number });
                    table.ForeignKey(
                        name: "FK_upload_parts_uploads_upload_id",
                        column: x => x.upload_id,
                        principalTable: "uploads",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_upload_parts_status",
                table: "upload_parts",
                column: "status");

            migrationBuilder.CreateIndex(
                name: "ix_upload_parts_upload_id_status",
                table: "upload_parts",
                columns: new[] { "upload_id", "status" });

            migrationBuilder.CreateIndex(
                name: "ix_uploads_api_key_id",
                table: "uploads",
                column: "api_key_id");

            migrationBuilder.CreateIndex(
                name: "ix_uploads_expires_at",
                table: "uploads",
                column: "expires_at");

            migrationBuilder.CreateIndex(
                name: "IX_uploads_partition_id",
                table: "uploads",
                column: "partition_id");

            migrationBuilder.CreateIndex(
                name: "ix_uploads_s3_upload_id",
                table: "uploads",
                column: "s3_upload_id",
                unique: true,
                filter: "s3_upload_id IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "upload_parts");

            migrationBuilder.DropTable(
                name: "uploads");
        }
    }
}
