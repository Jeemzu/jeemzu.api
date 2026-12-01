using System;
using JeemzuApi.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace JeemzuApi.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20261130162200_AddBudgetAlertDeliveries")]
public partial class AddBudgetAlertDeliveries : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "BudgetAlertDeliveries",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                UserId = table.Column<Guid>(type: "uuid", nullable: false),
                Fingerprint = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                SentAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_BudgetAlertDeliveries", row => row.Id);
                table.ForeignKey(
                    name: "FK_BudgetAlertDeliveries_Users_UserId",
                    column: row => row.UserId,
                    principalTable: "Users",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_BudgetAlertDeliveries_SentAt",
            table: "BudgetAlertDeliveries",
            column: "SentAt");
        migrationBuilder.CreateIndex(
            name: "IX_BudgetAlertDeliveries_UserId_Fingerprint",
            table: "BudgetAlertDeliveries",
            columns: new[] { "UserId", "Fingerprint" },
            unique: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(name: "BudgetAlertDeliveries");
    }
}
