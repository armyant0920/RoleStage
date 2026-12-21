using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RoleStage.Data.SqlServer.Migrations
{
    /// <inheritdoc />
    public partial class PacingAndMaxMessages : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "Pacing",
                table: "Stages",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "MaxMessages",
                table: "Roles",
                type: "int",
                nullable: false,
                defaultValue: 0);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Pacing",
                table: "Stages");

            migrationBuilder.DropColumn(
                name: "MaxMessages",
                table: "Roles");
        }
    }
}
