using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MatchEngine.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddSubmitCommandResult : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ResultJson",
                table: "OrderCommands",
                type: "nvarchar(max)",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ResultJson",
                table: "OrderCommands");
        }
    }
}
