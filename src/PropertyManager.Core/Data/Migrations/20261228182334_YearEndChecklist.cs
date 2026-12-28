using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace PropertyManager.Core.Data.Migrations
{
    /// <inheritdoc />
    public partial class YearEndChecklist : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "TaxChecklistItems",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    Year = table.Column<int>(type: "INTEGER", nullable: false),
                    Title = table.Column<string>(type: "TEXT", nullable: false),
                    Status = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TaxChecklistItems", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "TaxChecklistFiles",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    TaxChecklistItemId = table.Column<int>(type: "INTEGER", nullable: false),
                    FileName = table.Column<string>(type: "TEXT", nullable: false),
                    StorageKey = table.Column<string>(type: "TEXT", nullable: false),
                    IncludeInHandoff = table.Column<bool>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TaxChecklistFiles", x => x.Id);
                    table.ForeignKey(
                        name: "FK_TaxChecklistFiles_TaxChecklistItems_TaxChecklistItemId",
                        column: x => x.TaxChecklistItemId,
                        principalTable: "TaxChecklistItems",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_TaxChecklistFiles_TaxChecklistItemId",
                table: "TaxChecklistFiles",
                column: "TaxChecklistItemId");

            migrationBuilder.CreateIndex(
                name: "IX_TaxChecklistItems_Year",
                table: "TaxChecklistItems",
                column: "Year");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "TaxChecklistFiles");

            migrationBuilder.DropTable(
                name: "TaxChecklistItems");
        }
    }
}
