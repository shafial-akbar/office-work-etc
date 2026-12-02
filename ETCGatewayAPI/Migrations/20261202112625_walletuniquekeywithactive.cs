using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ETCGatewayAPI.Migrations
{
    /// <inheritdoc />
    public partial class walletuniquekeywithactive : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<string>(
                name: "Status",
                table: "TBL_Vehicles",
                type: "text",
                nullable: false,
                defaultValue: "Active",
                oldClrType: typeof(string),
                oldType: "text");

            migrationBuilder.CreateIndex(
                name: "IX_TBL_Vehicles_VehicleRegistrationNumber",
                table: "TBL_Vehicles",
                column: "VehicleRegistrationNumber",
                unique: true,
                filter: "\"Status\" = 'Active'");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_TBL_Vehicles_VehicleRegistrationNumber",
                table: "TBL_Vehicles");

            migrationBuilder.AlterColumn<string>(
                name: "Status",
                table: "TBL_Vehicles",
                type: "text",
                nullable: false,
                oldClrType: typeof(string),
                oldType: "text",
                oldDefaultValue: "Active");
        }
    }
}
