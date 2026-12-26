using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Navislamia.Game.DataAccess.Migrations.Telecaster
{
    /// <summary>
    /// A marker: the items made before the birth rule stand at level 1 and +0 whatever their resource says. The resources
    /// live in Arcadia, so <see cref="Navislamia.Game.Services.ItemBirthBackfill"/> fixes them right after, once.
    /// </summary>
    public partial class Version0032_ItemBirthBackfill : Migration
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
