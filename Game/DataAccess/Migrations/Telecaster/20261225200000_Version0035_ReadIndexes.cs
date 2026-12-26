using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Navislamia.Game.DataAccess.Migrations.Telecaster
{
    /// <summary>
    /// What a populated server reads at each world entry without scanning a table, what the lobby shows without reading
    /// the bags, and item rows without their empty arrays.
    /// </summary>
    public partial class Version0035_ReadIndexes : Migration
    {
        private const string NotDeleted = "\"DeletedOn\" IS NULL";

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Before the indexes: they are then built once, over the shorter rows.
            migrationBuilder.DropIndex(name: "IX_Items_RelatedAuctionId", table: "Items");
            migrationBuilder.DropIndex(name: "IX_Items_AccountId", table: "Items");
            migrationBuilder.DropIndex(name: "IX_Items_CharacterId", table: "Items");
            migrationBuilder.Sql("""
                UPDATE "Items" SET
                    "SocketItemIds" = CASE WHEN 0 = ALL ("SocketItemIds") THEN NULL ELSE "SocketItemIds" END,
                    "RandomOptionTypes" = NULLIF("RandomOptionTypes", '{}'),
                    "RandomOptionVars" = NULLIF("RandomOptionVars", '{}'),
                    "RandomOptionValues" = NULLIF("RandomOptionValues", '{}')
                WHERE 0 = ALL ("SocketItemIds") OR "RandomOptionTypes" = '{}' OR "RandomOptionVars" = '{}' OR "RandomOptionValues" = '{}';
                """);

            migrationBuilder.CreateIndex(name: "IX_Items_CharacterId_ItemResourceId", table: "Items",
                columns: new[] { "CharacterId", "ItemResourceId" });
            migrationBuilder.CreateIndex(name: "IX_Items_Worn", table: "Items", column: "CharacterId",
                filter: NotDeleted + " AND \"WearInfo\" <> -1");
            migrationBuilder.CreateIndex(name: "IX_Items_AccountId", table: "Items", column: "AccountId",
                filter: "\"AccountId\" IS NOT NULL");
            migrationBuilder.CreateIndex(name: "IX_Items_RelatedAuctionId", table: "Items", column: "RelatedAuctionId",
                filter: "\"RelatedAuctionId\" IS NOT NULL");

            migrationBuilder.CreateIndex(name: "IX_CharacterQuests_CharacterId_Code_All", table: "CharacterQuests",
                    columns: new[] { "CharacterId", "Code" })
                .Annotation("Npgsql:IndexInclude", new[] { "CreatedOn" });
            migrationBuilder.CreateIndex(name: "IX_Summons_CharacterId", table: "Summons", column: "CharacterId");
            migrationBuilder.CreateIndex(name: "IX_DonationScores_Podium", table: "DonationScores",
                    columns: new[] { "Period", "Score", "CharacterId" }, descending: new[] { false, true, false }, filter: NotDeleted)
                .Annotation("Npgsql:IndexInclude", new[] { "RewardTaken" });
            migrationBuilder.CreateIndex(name: "IX_AuctionListings_HighestBidderId", table: "AuctionListings",
                column: "HighestBidderId");

            migrationBuilder.CreateIndex(name: "IX_CharacterSkills_CharacterId", table: "CharacterSkills", column: "CharacterId");
            migrationBuilder.CreateIndex(name: "IX_SummonSkills_SummonId", table: "SummonSkills", column: "SummonId");
            migrationBuilder.CreateIndex(name: "IX_CharacterFriends_OwnerId", table: "CharacterFriends", column: "OwnerId");

            // The creation refuses a name taken in another case, so the index is unique: the database then says it too. A
            // database that already holds two such names keeps them, with a plain index and a warning naming them.
            migrationBuilder.Sql("""
                DO $$
                DECLARE taken text;
                BEGIN
                    SELECT string_agg(name, ', ') INTO taken FROM (
                        SELECT lower("CharacterName") AS name FROM "Characters" WHERE "DeletedOn" IS NULL
                        GROUP BY 1 HAVING count(*) > 1) AS twice;
                    IF taken IS NULL THEN
                        CREATE UNIQUE INDEX "IX_Characters_LowerName" ON "Characters" (lower("CharacterName")) WHERE "DeletedOn" IS NULL;
                    ELSE
                        RAISE WARNING 'Several characters share a name: %', taken;
                        CREATE INDEX "IX_Characters_LowerName" ON "Characters" (lower("CharacterName")) WHERE "DeletedOn" IS NULL;
                    END IF;
                END $$;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // The arrays stay NULL: the version before reads them as well.
            migrationBuilder.Sql("""DROP INDEX "IX_Characters_LowerName";""");
            migrationBuilder.DropIndex(name: "IX_CharacterFriends_OwnerId", table: "CharacterFriends");
            migrationBuilder.DropIndex(name: "IX_SummonSkills_SummonId", table: "SummonSkills");
            migrationBuilder.DropIndex(name: "IX_CharacterSkills_CharacterId", table: "CharacterSkills");
            migrationBuilder.DropIndex(name: "IX_AuctionListings_HighestBidderId", table: "AuctionListings");
            migrationBuilder.DropIndex(name: "IX_DonationScores_Podium", table: "DonationScores");
            migrationBuilder.DropIndex(name: "IX_Summons_CharacterId", table: "Summons");
            migrationBuilder.DropIndex(name: "IX_CharacterQuests_CharacterId_Code_All", table: "CharacterQuests");
            migrationBuilder.DropIndex(name: "IX_Items_RelatedAuctionId", table: "Items");
            migrationBuilder.DropIndex(name: "IX_Items_AccountId", table: "Items");
            migrationBuilder.DropIndex(name: "IX_Items_Worn", table: "Items");
            migrationBuilder.DropIndex(name: "IX_Items_CharacterId_ItemResourceId", table: "Items");
            migrationBuilder.CreateIndex(name: "IX_Items_CharacterId", table: "Items", column: "CharacterId");
            migrationBuilder.CreateIndex(name: "IX_Items_AccountId", table: "Items", column: "AccountId");
            migrationBuilder.CreateIndex(name: "IX_Items_RelatedAuctionId", table: "Items", column: "RelatedAuctionId");
        }
    }
}
