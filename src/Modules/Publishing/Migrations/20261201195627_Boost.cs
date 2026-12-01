using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TriSoftic.GrowthEngine.Modules.Publishing.Migrations
{
    /// <inheritdoc />
    public partial class Boost : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "boost_settings",
                schema: "publishing",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    OrganizationId = table.Column<Guid>(type: "uuid", nullable: false),
                    ProductId = table.Column<Guid>(type: "uuid", nullable: false),
                    Enabled = table.Column<bool>(type: "boolean", nullable: false),
                    AdAccountId = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    DailyBudgetMinor = table.Column<int>(type: "integer", nullable: false),
                    Days = table.Column<int>(type: "integer", nullable: false),
                    Countries = table.Column<string>(type: "character varying(60)", maxLength: 60, nullable: false),
                    Currency = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                    LastError = table.Column<string>(type: "character varying(600)", maxLength: 600, nullable: true),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_boost_settings", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "boosts",
                schema: "publishing",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    OrganizationId = table.Column<Guid>(type: "uuid", nullable: false),
                    ProductId = table.Column<Guid>(type: "uuid", nullable: false),
                    ContentItemId = table.Column<Guid>(type: "uuid", nullable: false),
                    PublishedPostId = table.Column<Guid>(type: "uuid", nullable: false),
                    ProviderPostId = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: false),
                    AdAccountId = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    CampaignId = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    AdSetId = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    AdId = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    DailyBudgetMinor = table.Column<int>(type: "integer", nullable: false),
                    Days = table.Column<int>(type: "integer", nullable: false),
                    SpendCapMinor = table.Column<long>(type: "bigint", nullable: false),
                    Currency = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                    ReachBefore = table.Column<long>(type: "bigint", nullable: true),
                    StartsAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    EndsAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Status = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    SpendMinor = table.Column<long>(type: "bigint", nullable: true),
                    Reach = table.Column<long>(type: "bigint", nullable: true),
                    Impressions = table.Column<long>(type: "bigint", nullable: true),
                    Note = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    LastSyncedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_boosts", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_boost_settings_ProductId",
                schema: "publishing",
                table: "boost_settings",
                column: "ProductId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_boosts_ProductId_Status",
                schema: "publishing",
                table: "boosts",
                columns: new[] { "ProductId", "Status" });

            migrationBuilder.CreateIndex(
                name: "IX_boosts_PublishedPostId",
                schema: "publishing",
                table: "boosts",
                column: "PublishedPostId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "boost_settings",
                schema: "publishing");

            migrationBuilder.DropTable(
                name: "boosts",
                schema: "publishing");
        }
    }
}
