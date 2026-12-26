using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Navislamia.Game.DataAccess.Migrations.Telecaster
{
    /// <summary>
    /// A marker: the creature cards enhanced before their durability existed hold 0, which now reads as worn out. The maxima
    /// live in Arcadia, so <see cref="Navislamia.Game.Services.CreatureCardDurabilityBackfill"/> fills them right after, once.
    /// </summary>
    public partial class Version0030_CreatureCardDurabilityBackfill : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {

        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {

        }
    }
}
