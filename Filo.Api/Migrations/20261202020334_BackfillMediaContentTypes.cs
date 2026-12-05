using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Filo.Api.Migrations
{
    /// <summary>
    /// Fills in the content type of media uploaded without one.
    /// </summary>
    /// <remarks>
    /// The MAUI client sent uploads without a part Content-Type, so the API
    /// stored "" (and media uploaded before ContentType was recorded also has
    /// ""). The client then treated those files as neither audio nor video:
    /// no artwork during playback, no conversion, no grafting.
    ///
    /// Only rows whose type is empty or application/octet-stream are changed,
    /// and only when the file extension is a known media type, so the
    /// migration is safe to run more than once and never overwrites a real
    /// type. The table is a fixed copy of MediaContentTypes.ByExtension, so
    /// later edits there do not change what this migration did.
    /// </remarks>
    public partial class BackfillMediaContentTypes : Migration
    {
        private static readonly (string Extension, string ContentType)[] KnownTypes =
        {
            ("mp3", "audio/mpeg"),
            ("wav", "audio/wav"),
            ("flac", "audio/flac"),
            ("m4a", "audio/mp4"),
            ("aac", "audio/aac"),
            ("ogg", "audio/ogg"),
            ("oga", "audio/ogg"),
            ("opus", "audio/opus"),
            ("wma", "audio/x-ms-wma"),
            ("mp4", "video/mp4"),
            ("m4v", "video/mp4"),
            ("webm", "video/webm"),
            ("mkv", "video/x-matroska"),
            ("mov", "video/quicktime"),
            ("avi", "video/x-msvideo"),
            ("wmv", "video/x-ms-wmv")
        };

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            var cases = string.Join("\n", KnownTypes.Select(t =>
                $"            WHEN '{t.Extension}' THEN '{t.ContentType}'"));

            // The extension comes from the original file name, or from the
            // S3 key (which keeps the uploaded extension) when the name has none.
            migrationBuilder.Sql($"""
                UPDATE "MediaFiles" AS m
                SET "ContentType" = mapped.content_type
                FROM (
                    SELECT "MediaFileId",
                        CASE lower(COALESCE(
                                substring("OriginalFileName" from '\.([A-Za-z0-9]+)$'),
                                substring("S3ObjectKey" from '\.([A-Za-z0-9]+)$')))
                {cases}
                        END AS content_type
                    FROM "MediaFiles"
                    WHERE btrim("ContentType") = '' OR lower("ContentType") = 'application/octet-stream'
                ) AS mapped
                WHERE m."MediaFileId" = mapped."MediaFileId"
                  AND mapped.content_type IS NOT NULL;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Intentionally empty: the previous values were blank or generic
            // and restoring them would only bring the bug back.
        }
    }
}
