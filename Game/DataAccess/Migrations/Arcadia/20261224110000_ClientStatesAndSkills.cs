using System.IO;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Navislamia.Game.DataAccess.Migrations.Arcadia
{
    /// <summary>
    /// The states and skills the 7.3 client knows: 70 states an earlier copy lacked, and the rows it held with older values.
    /// <c>StateTimeType</c> becomes an integer, one of its flags being bit 16.
    /// </summary>
    public partial class ClientStatesAndSkills : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<int>(name: "StateTimeType", table: "StateResources", type: "integer", nullable: false,
                oldClrType: typeof(short), oldType: "smallint");
            // Bit 15 had been stored as the sign of a smallint.
            migrationBuilder.Sql("UPDATE \"StateResources\" SET \"StateTimeType\" = \"StateTimeType\" & 65535 WHERE \"StateTimeType\" < 0;");

            using var source = typeof(ClientStatesAndSkills).Assembly.GetManifestResourceStream("Navislamia.ClientStatesAndSkills.sql")
                ?? throw new InvalidDataException("Missing embedded client states and skills");
            using var reader = new StreamReader(source);
            migrationBuilder.Sql(reader.ReadToEnd());
        }

        /// <summary>The column goes back to its width; the older values cannot be rebuilt.</summary>
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("UPDATE \"StateResources\" SET \"StateTimeType\" = \"StateTimeType\" & 32767;");
            migrationBuilder.AlterColumn<short>(name: "StateTimeType", table: "StateResources", type: "smallint", nullable: false,
                oldClrType: typeof(int), oldType: "integer");
        }
    }
}
