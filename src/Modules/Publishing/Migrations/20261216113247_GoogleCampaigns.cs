using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TriSoftic.GrowthEngine.Modules.Publishing.Migrations
{
    /// <inheritdoc />
    public partial class GoogleCampaigns : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<long>(
                name: "Conversions",
                schema: "publishing",
                table: "ad_campaigns",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Platform",
                schema: "publishing",
                table: "ad_campaigns",
                type: "character varying(10)",
                maxLength: 10,
                nullable: false,
                defaultValue: "Meta");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Conversions",
                schema: "publishing",
                table: "ad_campaigns");

            migrationBuilder.DropColumn(
                name: "Platform",
                schema: "publishing",
                table: "ad_campaigns");
        }
    }
}
