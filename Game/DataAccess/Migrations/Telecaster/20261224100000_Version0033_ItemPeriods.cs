using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Navislamia.Game.DataAccess.Migrations.Telecaster
{
    /// <summary>
    /// When an item of limited duration runs out, and whether a donor took the reward of a month's ranking. The periods live
    /// in Arcadia, so <see cref="Navislamia.Game.Services.ItemPeriodBackfill"/> starts the items already held right after, once.
    /// </summary>
    public partial class Version0033_ItemPeriods : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "ExpiresAt",
                table: "Items",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "RewardTaken",
                table: "DonationScores",
                type: "boolean",
                nullable: false,
                defaultValue: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ExpiresAt",
                table: "Items");

            migrationBuilder.DropColumn(
                name: "RewardTaken",
                table: "DonationScores");
        }
    }
}
