using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Navislamia.Game.DataAccess.Migrations.Telecaster
{
    /// <summary>
    /// A marker: the items socketed before the stones wore out hold no endurance, which now reads as exhausted. The maxima
    /// live in Arcadia, so <see cref="Navislamia.Game.Services.SoulstoneEnduranceBackfill"/> fills them right after, once.
    /// </summary>
    public partial class Version0029_SoulstoneEnduranceBackfill : Migration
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
