using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RoleStage.Data.SqlServer.Migrations
{
    /// <inheritdoc />
    public partial class RoleReplyHours : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ReplyHours",
                table: "Roles",
                type: "nvarchar(300)",
                maxLength: 300,
                nullable: false,
                defaultValue: "");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ReplyHours",
                table: "Roles");
        }
    }
}
