using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OutPost2.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class OAuthClientLastUsed : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "LastUsedAt",
                table: "oauth_clients",
                type: "timestamp with time zone",
                nullable: true);

            // A client's last use, as far as its tokens remember it (OP2-329). Without this
            // every existing client would count as idle since registration, and one whose
            // grant was revoked last week would be deleted as soon as its tokens were.
            migrationBuilder.Sql("""
                UPDATE oauth_clients c
                SET "LastUsedAt" = u.last_used
                FROM (
                    SELECT "ClientId", MAX(GREATEST("IssuedAt", COALESCE("LastUsedAt", "IssuedAt"))) AS last_used
                    FROM oauth_tokens
                    GROUP BY "ClientId"
                ) u
                WHERE u."ClientId" = c."ClientId";
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "LastUsedAt",
                table: "oauth_clients");
        }
    }
}
