using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Navislamia.Game.DataAccess.Migrations.Telecaster
{
    /// <inheritdoc />
    public partial class Version0028_FilterSoftDeletedSkillIndexes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_CharacterSkills_CharacterId_SkillId",
                table: "CharacterSkills");

            migrationBuilder.CreateIndex(
                name: "IX_CharacterSkills_CharacterId_SkillId",
                table: "CharacterSkills",
                columns: new[] { "CharacterId", "SkillId" },
                unique: true,
                filter: "\"DeletedOn\" IS NULL");

            migrationBuilder.DropIndex(
                name: "IX_SummonSkills_SummonId_SkillId",
                table: "SummonSkills");

            migrationBuilder.CreateIndex(
                name: "IX_SummonSkills_SummonId_SkillId",
                table: "SummonSkills",
                columns: new[] { "SummonId", "SkillId" },
                unique: true,
                filter: "\"DeletedOn\" IS NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_CharacterSkills_CharacterId_SkillId",
                table: "CharacterSkills");

            migrationBuilder.CreateIndex(
                name: "IX_CharacterSkills_CharacterId_SkillId",
                table: "CharacterSkills",
                columns: new[] { "CharacterId", "SkillId" },
                unique: true);

            migrationBuilder.DropIndex(
                name: "IX_SummonSkills_SummonId_SkillId",
                table: "SummonSkills");

            migrationBuilder.CreateIndex(
                name: "IX_SummonSkills_SummonId_SkillId",
                table: "SummonSkills",
                columns: new[] { "SummonId", "SkillId" },
                unique: true);
        }
    }
}
