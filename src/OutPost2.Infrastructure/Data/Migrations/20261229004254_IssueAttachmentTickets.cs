using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OutPost2.Infrastructure.Data.Migrations
{
    /// <summary>
    /// Download tickets for YouTrack attachments (OP2-307). A ticket now names either a mail
    /// message or an issue, never both and never neither. Existing rows all have a MessageId
    /// and get a null IssueKey, so they pass the constraint and keep working as mail tickets;
    /// code that predates this column keeps inserting mail tickets the same way.
    /// </summary>
    public partial class IssueAttachmentTickets : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<string>(
                name: "MessageId",
                table: "download_tickets",
                type: "text",
                nullable: true,
                oldClrType: typeof(string),
                oldType: "text");

            migrationBuilder.AddColumn<string>(
                name: "IssueKey",
                table: "download_tickets",
                type: "character varying(100)",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_download_tickets_one_source",
                table: "download_tickets",
                sql: "(\"MessageId\" IS NULL) <> (\"IssueKey\" IS NULL)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_download_tickets_one_source",
                table: "download_tickets");

            // Issue tickets have no MessageId and could not survive it becoming required
            // again. They live fifteen minutes; dropping the outstanding ones costs a new link.
            migrationBuilder.Sql("DELETE FROM download_tickets WHERE \"MessageId\" IS NULL;");

            migrationBuilder.DropColumn(
                name: "IssueKey",
                table: "download_tickets");

            migrationBuilder.AlterColumn<string>(
                name: "MessageId",
                table: "download_tickets",
                type: "text",
                nullable: false,
                defaultValue: "",
                oldClrType: typeof(string),
                oldType: "text",
                oldNullable: true);
        }
    }
}
