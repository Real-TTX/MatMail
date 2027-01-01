using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MatMail.Migrations
{
    /// <inheritdoc />
    public partial class AttachmentNames : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "AttachmentNames",
                table: "MailMessage",
                type: "text",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_MailMessage_WithoutAttachmentNames",
                table: "MailMessage",
                column: "MailboxId",
                filter: "\"HasAttachments\" AND \"AttachmentNames\" IS NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_MailMessage_WithoutAttachmentNames",
                table: "MailMessage");

            migrationBuilder.DropColumn(
                name: "AttachmentNames",
                table: "MailMessage");
        }
    }
}
