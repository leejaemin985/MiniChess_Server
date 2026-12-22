using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MiniChess.Server.Users.Migrations
{
    /// <inheritdoc />
    public partial class AddAccessTokenRevokedAt : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "revoked_at",
                table: "access_tokens",
                type: "datetime(6)",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "revoked_at",
                table: "access_tokens");
        }
    }
}
