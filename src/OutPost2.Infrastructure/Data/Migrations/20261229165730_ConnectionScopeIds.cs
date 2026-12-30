using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OutPost2.Infrastructure.Data.Migrations
{
    /// <summary>
    /// Rewrites every stored connection limit from labels to connection ids (OP2-323), on
    /// authorisation codes and tokens alike — refresh tokens live indefinitely (OP2-324), so
    /// a label list left on one would be read by the new code for as long as it is renewed.
    /// <para>
    /// Per row, each label is matched against <b>that row's user's</b> connections, case-
    /// insensitively and trimmed, exactly as the old label comparison did. Labels that match
    /// nothing are dropped.
    /// </para>
    /// <para>
    /// <b>Fails closed.</b> A non-empty list where nothing matches becomes <c>none</c> — a
    /// limit to nothing — and never the empty string, which means every connection. The app
    /// reads any non-empty value without a valid id the same way, so a row this somehow
    /// missed fails closed too. An empty value stays empty: it was "all" and still is.
    /// </para>
    /// <para>
    /// No schema change; the column keeps its type and its default.
    /// </para>
    /// </summary>
    public partial class ConnectionScopeIds : Migration
    {
        /// <summary>Labels → ids, for one table holding <c>UserId</c> and <c>ConnectionScope</c>.</summary>
        public static string LabelsToIds(string table) => $"""
            UPDATE "{table}" AS g
            SET "ConnectionScope" = COALESCE((
                    SELECT string_agg(c."Id"::text, E'\n' ORDER BY c."Id")
                    FROM "connections" AS c
                    WHERE c."UserId" = g."UserId"
                      AND EXISTS (
                          SELECT 1
                          FROM unnest(string_to_array(g."ConnectionScope", E'\n')) AS entry
                          WHERE lower(btrim(entry, E' \t\r')) = lower(c."Label"))),
                'none')
            WHERE btrim(g."ConnectionScope", E' \t\r\n') <> '';
            """;

        /// <summary>
        /// Ids → today's labels, for a rollback. A limit to nothing has no label form, so it
        /// is left as <c>none</c>; the build this rolls back to never enforced the limit, and
        /// shows it as a name that matches nothing.
        /// </summary>
        public static string IdsToLabels(string table) => $"""
            UPDATE "{table}" AS g
            SET "ConnectionScope" = COALESCE((
                    SELECT string_agg(c."Label", E'\n' ORDER BY c."Label")
                    FROM "connections" AS c
                    WHERE c."UserId" = g."UserId"
                      AND c."Id"::text IN (
                          SELECT lower(btrim(entry, E' \t\r'))
                          FROM unnest(string_to_array(g."ConnectionScope", E'\n')) AS entry)),
                'none')
            WHERE btrim(g."ConnectionScope", E' \t\r\n') <> '';
            """;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(LabelsToIds("oauth_auth_codes"));
            migrationBuilder.Sql(LabelsToIds("oauth_tokens"));
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(IdsToLabels("oauth_auth_codes"));
            migrationBuilder.Sql(IdsToLabels("oauth_tokens"));
        }
    }
}
