using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TriSoftic.GrowthEngine.Modules.Planning.Migrations
{
    /// <inheritdoc />
    public partial class Growth : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Hashtags",
                schema: "planning",
                table: "instagram_mirrors",
                type: "character varying(400)",
                maxLength: 400,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "growth_playbooks",
                schema: "planning",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    OrganizationId = table.Column<Guid>(type: "uuid", nullable: false),
                    ProductId = table.Column<Guid>(type: "uuid", nullable: false),
                    HashtagsJson = table.Column<string>(type: "jsonb", nullable: false),
                    KeywordsJson = table.Column<string>(type: "jsonb", nullable: false),
                    CommunitiesJson = table.Column<string>(type: "jsonb", nullable: false),
                    GeneratedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LastTriedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    Model = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: true),
                    CostUsd = table.Column<decimal>(type: "numeric", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_growth_playbooks", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "growth_tasks",
                schema: "planning",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    OrganizationId = table.Column<Guid>(type: "uuid", nullable: false),
                    ProductId = table.Column<Guid>(type: "uuid", nullable: false),
                    Day = table.Column<DateOnly>(type: "date", nullable: false),
                    Kind = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    Title = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: false),
                    Detail = table.Column<string>(type: "character varying(1500)", maxLength: 1500, nullable: false),
                    Draft = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: true),
                    Done = table.Column<bool>(type: "boolean", nullable: false),
                    DoneAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_growth_tasks", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_growth_playbooks_ProductId",
                schema: "planning",
                table: "growth_playbooks",
                column: "ProductId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_growth_tasks_ProductId_Day",
                schema: "planning",
                table: "growth_tasks",
                columns: new[] { "ProductId", "Day" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "growth_playbooks",
                schema: "planning");

            migrationBuilder.DropTable(
                name: "growth_tasks",
                schema: "planning");

            migrationBuilder.DropColumn(
                name: "Hashtags",
                schema: "planning",
                table: "instagram_mirrors");
        }
    }
}
