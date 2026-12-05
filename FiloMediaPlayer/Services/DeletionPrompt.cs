using System.Net;

namespace FiloMediaPlayer.Services
{
    /// <summary>
    /// The shared delete flow of the editor pages: confirm, send the DELETE,
    /// and report the outcome.
    /// </summary>
    public static class DeletionPrompt
    {
        /// <summary>
        /// Asks the user to confirm, then deletes the item.
        /// </summary>
        /// <param name="itemType">e.g. "playlist"; used in the dialog text.</param>
        /// <param name="itemName">Shown in the dialog to identify the item.</param>
        /// <param name="consequences">What is and isn't affected.</param>
        /// <returns>
        /// True if the item is gone (deleted now or already missing), so the
        /// editor should close. False if the user canceled or it failed.
        /// </returns>
        public static async Task<bool> ConfirmAndDeleteAsync(
            Page page,
            FiloApiService apiService,
            string endpoint,
            string itemType,
            string itemName,
            string consequences)
        {
            var displayName = string.IsNullOrWhiteSpace(itemName) ? $"this {itemType}" : $"\"{itemName}\"";

            bool confirmed = await page.DisplayAlertAsync(
                $"Delete {itemType}?",
                $"{displayName} will be permanently deleted. {consequences}",
                "Delete",
                "Cancel");

            if (!confirmed)
                return false;

            string action = $"delete the {itemType}";

            try
            {
                using var response = await apiService.DeleteAsync(endpoint);

                if (response.IsSuccessStatusCode)
                {
                    await page.DisplayAlertAsync("Deleted", $"{Capitalize(displayName)} was deleted.", "Close");
                    return true;
                }

                if (response.StatusCode == HttpStatusCode.NotFound)
                {
                    // Deleted elsewhere (or never visible to this user).
                    await page.DisplayAlertAsync(
                        "Not Found",
                        $"This {itemType} no longer exists. It may already have been deleted.",
                        "Close");
                    return true;
                }

                await ErrorPresenter.ShowAsync(page, response, action);
                return false;
            }
            catch (Exception ex)
            {
                // A timeout may hide a deletion that did happen.
                await ErrorPresenter.ShowAsync(page, ex, action, mayHaveSucceeded: true);
                return false;
            }
        }

        private static string Capitalize(string text) =>
            text.Length > 0 && char.IsLower(text[0]) ? char.ToUpperInvariant(text[0]) + text[1..] : text;
    }
}
