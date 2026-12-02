using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TeachingAssistant.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    [DbContext(typeof(AppDbContext))]
    [Migration("20261202123000_GradingTestResults")]
    public partial class GradingTestResults : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "test_output",
                table: "gradings",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "tests_passed",
                table: "gradings",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "tests_total",
                table: "gradings",
                type: "integer",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "test_output",
                table: "gradings");

            migrationBuilder.DropColumn(
                name: "tests_passed",
                table: "gradings");

            migrationBuilder.DropColumn(
                name: "tests_total",
                table: "gradings");
        }
    }
}
