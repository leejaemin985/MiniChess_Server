using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MiniChess.Server.Users.Migrations
{
    /// <inheritdoc />
    public partial class AddPasswordCredentials : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "password_credentials",
                columns: table => new
                {
                    identity_id = table.Column<long>(type: "bigint", nullable: false),
                    algorithm = table.Column<string>(type: "varchar(32)", maxLength: 32, nullable: false, collation: "ascii_bin")
                        .Annotation("MySql:CharSet", "ascii"),
                    iterations = table.Column<int>(type: "int", nullable: false),
                    pepper_id = table.Column<int>(type: "int", nullable: false),
                    salt = table.Column<byte[]>(type: "binary(16)", fixedLength: true, maxLength: 16, nullable: false),
                    hash = table.Column<byte[]>(type: "binary(32)", fixedLength: true, maxLength: 32, nullable: false),
                    updated_at = table.Column<DateTime>(type: "datetime(6)", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_password_credentials", x => x.identity_id);
                    table.ForeignKey(
                        name: "FK_password_credentials_auth_identities_identity_id",
                        column: x => x.identity_id,
                        principalTable: "auth_identities",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                })
                .Annotation("MySql:CharSet", "utf8mb4");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "password_credentials");
        }
    }
}
