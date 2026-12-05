using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Signora.Core.Data.Migrations
{
    /// <summary>
    /// The model no longer declares the SQL defaults of the seven enum status/fit columns (EF warning 20601:
    /// a database-generated default with no sentinel). The columns keep their defaults in the database, which
    /// equal the enum's first member, so this migration changes nothing there and only updates the snapshot.
    /// </summary>
    public partial class QuietEnumDefaultWarning : Migration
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
