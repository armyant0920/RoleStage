using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RoleStage.Data.SqlServer.Migrations
{
    /// <inheritdoc />
    public partial class SocialPosting : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "ClaimedAt",
                table: "SocialDrafts",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Error",
                table: "SocialDrafts",
                type: "nvarchar(500)",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Note",
                table: "SocialDrafts",
                type: "nvarchar(40)",
                maxLength: 40,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "PostedCode",
                table: "SocialDrafts",
                type: "nvarchar(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "SendAfter",
                table: "SocialDrafts",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "SentAt",
                table: "SocialDrafts",
                type: "datetime2",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "SocialSchedules",
                columns: table => new
                {
                    Id = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    ClientId = table.Column<int>(type: "int", nullable: false),
                    Platform = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    Enabled = table.Column<bool>(type: "bit", nullable: false),
                    RoleId = table.Column<int>(type: "int", nullable: true),
                    IntervalMinutes = table.Column<int>(type: "int", nullable: false),
                    Hours = table.Column<string>(type: "nvarchar(300)", maxLength: 300, nullable: false),
                    Topics = table.Column<string>(type: "nvarchar(2000)", maxLength: 2000, nullable: false),
                    TopicIndex = table.Column<int>(type: "int", nullable: false),
                    AutoSend = table.Column<bool>(type: "bit", nullable: false),
                    AutoDelayMinutes = table.Column<int>(type: "int", nullable: false),
                    DailyCap = table.Column<int>(type: "int", nullable: false),
                    RefreshTrend = table.Column<bool>(type: "bit", nullable: false),
                    NextAt = table.Column<DateTime>(type: "datetime2", nullable: true),
                    LastRunAt = table.Column<DateTime>(type: "datetime2", nullable: true),
                    LastError = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SocialSchedules", x => x.Id);
                    table.ForeignKey(
                        name: "FK_SocialSchedules_ApiClients_ClientId",
                        column: x => x.ClientId,
                        principalTable: "ApiClients",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_SocialSchedules_Roles_RoleId",
                        column: x => x.RoleId,
                        principalTable: "Roles",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateIndex(
                name: "IX_SocialSchedules_ClientId_Platform",
                table: "SocialSchedules",
                columns: new[] { "ClientId", "Platform" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_SocialSchedules_RoleId",
                table: "SocialSchedules",
                column: "RoleId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "SocialSchedules");

            migrationBuilder.DropColumn(
                name: "ClaimedAt",
                table: "SocialDrafts");

            migrationBuilder.DropColumn(
                name: "Error",
                table: "SocialDrafts");

            migrationBuilder.DropColumn(
                name: "Note",
                table: "SocialDrafts");

            migrationBuilder.DropColumn(
                name: "PostedCode",
                table: "SocialDrafts");

            migrationBuilder.DropColumn(
                name: "SendAfter",
                table: "SocialDrafts");

            migrationBuilder.DropColumn(
                name: "SentAt",
                table: "SocialDrafts");
        }
    }
}
