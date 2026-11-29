using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SivaCom.Data.Migrations
{
    /// <inheritdoc />
    public partial class ReminderTemplates : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "parameter_names",
                schema: "comm",
                table: "application_templates",
                type: "character varying(400)",
                maxLength: 400,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "parameter_names",
                schema: "comm",
                table: "application_templates");
        }
    }
}
