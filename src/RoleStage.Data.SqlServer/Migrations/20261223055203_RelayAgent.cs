using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RoleStage.Data.SqlServer.Migrations
{
    /// <inheritdoc />
    public partial class RelayAgent : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "RelayConversations",
                columns: table => new
                {
                    Id = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    ClientId = table.Column<int>(type: "int", nullable: false),
                    Platform = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    Key = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    Name = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    IsGroup = table.Column<bool>(type: "bit", nullable: false),
                    StageId = table.Column<int>(type: "int", nullable: true),
                    Mode = table.Column<int>(type: "int", nullable: false),
                    Include = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: false),
                    Exclude = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: false),
                    MentionOnly = table.Column<bool>(type: "bit", nullable: false),
                    ReplyHours = table.Column<string>(type: "nvarchar(300)", maxLength: 300, nullable: false),
                    RoleId = table.Column<int>(type: "int", nullable: true),
                    Preview = table.Column<string>(type: "nvarchar(300)", maxLength: 300, nullable: false),
                    PreviewTime = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: false),
                    Unread = table.Column<int>(type: "int", nullable: false),
                    ReadMark = table.Column<string>(type: "nvarchar(400)", maxLength: 400, nullable: false),
                    FirstReadAt = table.Column<DateTime>(type: "datetime2", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "datetime2", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RelayConversations", x => x.Id);
                    table.ForeignKey(
                        name: "FK_RelayConversations_Stages_StageId",
                        column: x => x.StageId,
                        principalTable: "Stages",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "RelayProfiles",
                columns: table => new
                {
                    ClientId = table.Column<int>(type: "int", nullable: false),
                    MeName = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    RoleId = table.Column<int>(type: "int", nullable: true),
                    AutoDelaySeconds = table.Column<int>(type: "int", nullable: false),
                    HourlyCap = table.Column<int>(type: "int", nullable: false),
                    Paused = table.Column<bool>(type: "bit", nullable: false),
                    LastSeenAt = table.Column<DateTime>(type: "datetime2", nullable: true),
                    AgentInfo = table.Column<string>(type: "nvarchar(300)", maxLength: 300, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RelayProfiles", x => x.ClientId);
                    table.ForeignKey(
                        name: "FK_RelayProfiles_ApiClients_ClientId",
                        column: x => x.ClientId,
                        principalTable: "ApiClients",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_RelayConversations_ClientId_Platform_Key",
                table: "RelayConversations",
                columns: new[] { "ClientId", "Platform", "Key" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_RelayConversations_StageId",
                table: "RelayConversations",
                column: "StageId",
                unique: true,
                filter: "[StageId] IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "RelayConversations");

            migrationBuilder.DropTable(
                name: "RelayProfiles");
        }
    }
}
