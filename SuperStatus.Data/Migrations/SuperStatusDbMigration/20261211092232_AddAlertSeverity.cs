using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SuperStatus.Data.Migrations.SuperStatusDbMigration
{
    /// <inheritdoc />
    public partial class AddAlertSeverity : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "LastHeartbeatDegraded",
                table: "StatusCheckSet",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<int>(
                name: "AlertedSeverity",
                table: "StatusCheckAlertProfileSet",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "Severity",
                table: "AlertDeliveryLogSet",
                type: "integer",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "LastHeartbeatDegraded",
                table: "StatusCheckSet");

            migrationBuilder.DropColumn(
                name: "AlertedSeverity",
                table: "StatusCheckAlertProfileSet");

            migrationBuilder.DropColumn(
                name: "Severity",
                table: "AlertDeliveryLogSet");
        }
    }
}
