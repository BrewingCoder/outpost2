using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OutPost2.Infrastructure.Data.Migrations
{
    /// <summary>
    /// Refresh tokens get an end, and a family (OP2-324, OP2-325).
    /// <para>
    /// <b>Nobody is signed out by this.</b> Every token row that already exists is treated as
    /// issued at the moment of the migration: 30 days of absolute lifetime and 30 days to its
    /// next refresh, both counted from now. Its first refresh after the deploy hands out a
    /// successor under the configured limits, still inside the same 30 days.
    /// </para>
    /// <para>
    /// Each existing row gets a family of its own. Which row was rotated into which was never
    /// recorded, so the chains cannot be rebuilt: reuse detection covers rotations made after
    /// this migration, and a token rotated before it can still only be refused, as it was.
    /// </para>
    /// <para>
    /// <c>RotatedAt</c> stays null on every existing row, revoked ones included, because a row
    /// revoked by rotation and one revoked by the user look identical. Null means "never
    /// counts as a replay", which is the old behaviour.
    /// </para>
    /// <para>
    /// The columns are added nullable, filled, and only then made NOT NULL, so no row is ever
    /// left holding a zero family or a year-one deadline — values the app would read as one
    /// family shared by every legacy token, and as already expired.
    /// </para>
    /// </summary>
    public partial class RefreshTokenFamilies : Migration
    {
        /// <summary>The lifetime every pre-existing token is given, from the migration.</summary>
        public const string LegacyLifetime = "30 days";

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "FamilyId",
                table: "oauth_tokens",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "FamilyExpiresAt",
                table: "oauth_tokens",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "RefreshExpiresAt",
                table: "oauth_tokens",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "RotatedAt",
                table: "oauth_tokens",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "FamilyId",
                table: "oauth_auth_codes",
                type: "uuid",
                nullable: true);

            // gen_random_uuid() is evaluated per row, so every legacy token is its own family.
            // now() is the transaction's start, so every row gets the same deadline.
            migrationBuilder.Sql($"""
                UPDATE "oauth_tokens"
                SET "FamilyId"         = gen_random_uuid(),
                    "FamilyExpiresAt"  = now() + interval '{LegacyLifetime}',
                    "RefreshExpiresAt" = now() + interval '{LegacyLifetime}';
                """);

            migrationBuilder.Sql("""
                ALTER TABLE "oauth_tokens" ALTER COLUMN "FamilyId" SET NOT NULL;
                ALTER TABLE "oauth_tokens" ALTER COLUMN "FamilyExpiresAt" SET NOT NULL;
                ALTER TABLE "oauth_tokens" ALTER COLUMN "RefreshExpiresAt" SET NOT NULL;
                """);

            migrationBuilder.CreateIndex(
                name: "IX_oauth_tokens_FamilyId",
                table: "oauth_tokens",
                column: "FamilyId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_oauth_tokens_FamilyId",
                table: "oauth_tokens");

            migrationBuilder.DropColumn(
                name: "FamilyExpiresAt",
                table: "oauth_tokens");

            migrationBuilder.DropColumn(
                name: "FamilyId",
                table: "oauth_tokens");

            migrationBuilder.DropColumn(
                name: "RefreshExpiresAt",
                table: "oauth_tokens");

            migrationBuilder.DropColumn(
                name: "RotatedAt",
                table: "oauth_tokens");

            migrationBuilder.DropColumn(
                name: "FamilyId",
                table: "oauth_auth_codes");
        }
    }
}
