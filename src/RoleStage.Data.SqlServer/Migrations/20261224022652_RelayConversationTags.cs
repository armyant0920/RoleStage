using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RoleStage.Data.SqlServer.Migrations
{
    /// <inheritdoc />
    public partial class RelayConversationTags : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "ListOrder",
                table: "RelayConversations",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "Tags",
                table: "RelayConversations",
                type: "nvarchar(300)",
                maxLength: 300,
                nullable: false,
                defaultValue: "");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ListOrder",
                table: "RelayConversations");

            migrationBuilder.DropColumn(
                name: "Tags",
                table: "RelayConversations");
        }
    }
}
