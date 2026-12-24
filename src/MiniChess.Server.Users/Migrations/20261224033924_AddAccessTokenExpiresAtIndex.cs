using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MiniChess.Server.Users.Migrations
{
    /// <inheritdoc />
    public partial class AddAccessTokenExpiresAtIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_access_tokens_expires_at",
                table: "access_tokens",
                column: "expires_at");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_access_tokens_expires_at",
                table: "access_tokens");
        }
    }
}
