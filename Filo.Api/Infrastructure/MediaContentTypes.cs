namespace Filo.Api.Infrastructure
{
    /// <summary>
    /// Decides the content type stored for an uploaded media file.
    /// </summary>
    /// <remarks>
    /// The stored type matters: the client shows artwork during playback only
    /// for audio/*, streams video/* through its read-ahead player, and offers
    /// conversion/grafting only for audio/* and video/*. Clients do not always
    /// send a part Content-Type (Filo's MAUI client sent none, so uploads were
    /// stored with an empty type), so known extensions decide the type.
    ///
    /// The values match the types the processing pipeline writes for
    /// converted and grafted files. The BackfillMediaContentTypes migration
    /// repairs existing records with a copy of this table.
    /// </remarks>
    public static class MediaContentTypes
    {
        public const string Unknown = "application/octet-stream";

        public static readonly IReadOnlyDictionary<string, string> ByExtension =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                // Audio
                [".mp3"] = "audio/mpeg",
                [".wav"] = "audio/wav",
                [".flac"] = "audio/flac",
                [".m4a"] = "audio/mp4",
                [".aac"] = "audio/aac",
                [".ogg"] = "audio/ogg",
                [".oga"] = "audio/ogg",
                [".opus"] = "audio/opus",
                [".wma"] = "audio/x-ms-wma",

                // Video
                [".mp4"] = "video/mp4",
                [".m4v"] = "video/mp4",
                [".webm"] = "video/webm",
                [".mkv"] = "video/x-matroska",
                [".mov"] = "video/quicktime",
                [".avi"] = "video/x-msvideo",
                [".wmv"] = "video/x-ms-wmv"
            };

        /// <summary>
        /// The type to store: from the extension when it is known, otherwise
        /// the type the client declared, otherwise <see cref="Unknown"/>.
        /// </summary>
        public static string Resolve(string? declaredContentType, string? fileName)
        {
            var extension = Path.GetExtension(fileName ?? string.Empty);

            if (!string.IsNullOrEmpty(extension) &&
                ByExtension.TryGetValue(extension, out var known))
            {
                return known;
            }

            var declared = declaredContentType?.Trim();

            return string.IsNullOrEmpty(declared) ? Unknown : declared;
        }
    }
}
