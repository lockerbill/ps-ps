using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Psps.Index.Migrations
{
    /// <inheritdoc />
    public partial class M5S3Credentials : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "s3_credentials",
                columns: table => new
                {
                    id = table.Column<string>(type: "TEXT", nullable: false),
                    name = table.Column<string>(type: "TEXT", nullable: false),
                    access_key_id = table.Column<string>(type: "TEXT", nullable: false),
                    secret_encrypted = table.Column<string>(type: "TEXT", nullable: false),
                    scope = table.Column<string>(type: "TEXT", nullable: false),
                    created_at = table.Column<long>(type: "INTEGER", nullable: false),
                    last_used_at = table.Column<long>(type: "INTEGER", nullable: true),
                    revoked_at = table.Column<long>(type: "INTEGER", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_s3_credentials", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "ux_s3_credentials_access_key_id",
                table: "s3_credentials",
                column: "access_key_id",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "s3_credentials");
        }
    }
}
