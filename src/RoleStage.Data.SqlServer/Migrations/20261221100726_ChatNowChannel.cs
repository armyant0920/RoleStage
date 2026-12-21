using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RoleStage.Data.SqlServer.Migrations
{
    /// <inheritdoc />
    public partial class ChatNowChannel : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "Channel",
                table: "Stages",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<long>(
                name: "ChannelConversationId",
                table: "Stages",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "ChannelCursor",
                table: "Stages",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddColumn<string>(
                name: "OutboundError",
                table: "StageMessages",
                type: "nvarchar(300)",
                maxLength: 300,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "OutboundState",
                table: "StageMessages",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "ChatNowUrl",
                table: "ApiClients",
                type: "nvarchar(300)",
                maxLength: 300,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "ChatNowBots",
                columns: table => new
                {
                    Id = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    ClientId = table.Column<int>(type: "int", nullable: false),
                    RoleId = table.Column<int>(type: "int", nullable: false),
                    BotUserId = table.Column<int>(type: "int", nullable: false),
                    Token = table.Column<string>(type: "nvarchar(1000)", maxLength: 1000, nullable: false),
                    WebhookSecret = table.Column<string>(type: "nvarchar(1000)", maxLength: 1000, nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "datetime2", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ChatNowBots", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ChatNowBots_ApiClients_ClientId",
                        column: x => x.ClientId,
                        principalTable: "ApiClients",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_ChatNowBots_Roles_RoleId",
                        column: x => x.RoleId,
                        principalTable: "Roles",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Stages_Channel_ChannelConversationId",
                table: "Stages",
                columns: new[] { "Channel", "ChannelConversationId" });

            migrationBuilder.CreateIndex(
                name: "IX_StageMessages_OutboundState",
                table: "StageMessages",
                column: "OutboundState");

            migrationBuilder.CreateIndex(
                name: "IX_ChatNowBots_ClientId_BotUserId",
                table: "ChatNowBots",
                columns: new[] { "ClientId", "BotUserId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ChatNowBots_ClientId_RoleId",
                table: "ChatNowBots",
                columns: new[] { "ClientId", "RoleId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ChatNowBots_RoleId",
                table: "ChatNowBots",
                column: "RoleId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ChatNowBots");

            migrationBuilder.DropIndex(
                name: "IX_Stages_Channel_ChannelConversationId",
                table: "Stages");

            migrationBuilder.DropIndex(
                name: "IX_StageMessages_OutboundState",
                table: "StageMessages");

            migrationBuilder.DropColumn(
                name: "Channel",
                table: "Stages");

            migrationBuilder.DropColumn(
                name: "ChannelConversationId",
                table: "Stages");

            migrationBuilder.DropColumn(
                name: "ChannelCursor",
                table: "Stages");

            migrationBuilder.DropColumn(
                name: "OutboundError",
                table: "StageMessages");

            migrationBuilder.DropColumn(
                name: "OutboundState",
                table: "StageMessages");

            migrationBuilder.DropColumn(
                name: "ChatNowUrl",
                table: "ApiClients");
        }
    }
}
