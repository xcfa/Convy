using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Convy.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddFileEntriesIndexes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_FileEntries_InfoHash_LinkedDate",
                table: "FileEntries",
                columns: new[] { "InfoHash", "LinkedDate" });

            migrationBuilder.CreateIndex(
                name: "IX_FileEntries_LinkedDate",
                table: "FileEntries",
                column: "LinkedDate");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_FileEntries_InfoHash_LinkedDate",
                table: "FileEntries");

            migrationBuilder.DropIndex(
                name: "IX_FileEntries_LinkedDate",
                table: "FileEntries");
        }
    }
}
