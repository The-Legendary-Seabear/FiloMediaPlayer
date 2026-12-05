namespace FiloMediaPlayer.Utilities
{
    /// <summary>
    /// Suggests a media title from the selected file's name.
    /// </summary>
    public static class MediaTitleSuggestion
    {
        // Matches the title field's MaxLength.
        public const int MaxLength = 255;

        /// <summary>
        /// "Messmer the Impaler.mp3" becomes "Messmer the Impaler".
        /// </summary>
        public static string FromFileName(string? fileName)
        {
            if (string.IsNullOrWhiteSpace(fileName))
                return string.Empty;

            // Path.GetFileName also strips any directory a platform reports.
            var name = Path.GetFileName(fileName.Trim());
            var withoutExtension = Path.GetFileNameWithoutExtension(name).Trim();

            // ".mp3" alone has no name part; keep the full name rather than nothing.
            var title = withoutExtension.Length > 0 ? withoutExtension : name;

            return title.Length <= MaxLength ? title : title[..MaxLength].TrimEnd();
        }

        /// <summary>
        /// The title to show after a file is picked.
        /// </summary>
        /// <param name="currentTitle">What the title field contains now.</param>
        /// <param name="lastSuggestion">The title last filled in automatically, if any.</param>
        /// <param name="fileName">The newly selected file.</param>
        /// <returns>
        /// The suggestion when the field is empty or still holds the previous
        /// suggestion; otherwise the user's own title, unchanged.
        /// </returns>
        public static string Apply(string? currentTitle, string? lastSuggestion, string? fileName)
        {
            var suggestion = FromFileName(fileName);

            bool userTyped =
                !string.IsNullOrWhiteSpace(currentTitle) &&
                !string.Equals(currentTitle, lastSuggestion, StringComparison.Ordinal);

            if (userTyped || suggestion.Length == 0)
                return currentTitle ?? string.Empty;

            return suggestion;
        }
    }
}
