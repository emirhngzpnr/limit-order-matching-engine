using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MatchEngine.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddCommandIdempotencyKey : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "IdempotencyKey",
                table: "OrderCommands",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_OrderCommands_IdempotencyKey",
                table: "OrderCommands",
                column: "IdempotencyKey",
                unique: true,
                filter: "[IdempotencyKey] IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_OrderCommands_IdempotencyKey",
                table: "OrderCommands");

            migrationBuilder.DropColumn(
                name: "IdempotencyKey",
                table: "OrderCommands");
        }
    }
}
