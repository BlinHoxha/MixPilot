using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MixPilot.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class EnergyProfiles : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "EnergyProfiles",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    NormalizedName = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    Points = table.Column<string>(type: "character varying(4096)", maxLength: 4096, nullable: false),
                    OwnerKey = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Revision = table.Column<int>(type: "integer", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_EnergyProfiles", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_EnergyProfiles_OwnerKey_CreatedAt",
                table: "EnergyProfiles",
                columns: new[] { "OwnerKey", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_EnergyProfiles_OwnerKey_NormalizedName",
                table: "EnergyProfiles",
                columns: new[] { "OwnerKey", "NormalizedName" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "EnergyProfiles");
        }
    }
}
