using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MatchEngine.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddDurableOrderBookCheckpoints : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "OrderBookCheckpoints",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    SequenceNumber = table.Column<long>(type: "bigint", nullable: false),
                    FormatVersion = table.Column<int>(type: "int", nullable: false),
                    CreatedAtUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    PayloadJson = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    PayloadHash = table.Column<byte[]>(type: "varbinary(32)", maxLength: 32, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_OrderBookCheckpoints", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_OrderCommands_UnresolvedSubmit",
                table: "OrderCommands",
                column: "SequenceNumber",
                filter: "[CommandType] = 1 AND [IdempotencyKey] IS NOT NULL AND [ResultJson] IS NULL")
                .Annotation("SqlServer:Include", new[] { "ResultJson" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "OrderBookCheckpoints");

            migrationBuilder.DropIndex(
                name: "IX_OrderCommands_UnresolvedSubmit",
                table: "OrderCommands");
        }
    }
}
