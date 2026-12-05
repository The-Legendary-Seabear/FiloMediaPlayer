using FiloMediaPlayer.DTOs;
using System.Net.Http.Json;

namespace FiloMediaPlayer.Pages;

/// <summary>
/// Renames or deletes one thumbnail. Open it with the "EditThumbnailPage"
/// route and a "ThumbnailId" query parameter. After a save or delete it
/// returns to the page that opened it, which refreshes in OnAppearing.
/// </summary>
public partial class EditThumbnailPage : ContentPage, IQueryAttributable
{
    public int ThumbnailId { get; private set; }
    private readonly FiloApiService _apiService;

    private bool _thumbnailLoaded;
    private bool _isLoading;
    private bool _isSaving;
    private bool _isDeleting;

    // The saved name, so the delete dialog names the thumbnail as stored
    // rather than an unsaved edit.
    private string _thumbnailName = string.Empty;

    public EditThumbnailPage(FiloApiService apiService)
    {
        InitializeComponent();
        _apiService = apiService;
    }

    public void ApplyQueryAttributes(IDictionary<string, object> query)
    {
        if (query.TryGetValue("ThumbnailId", out var data))
        {
            ThumbnailId = (int)data;
        }
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();

        // A failed load is retried the next time the page appears. It loads
        // once so a retry never overwrites the user's edits.
        if (!_thumbnailLoaded && !_isLoading)
        {
            _isLoading = true;

            try
            {
                _thumbnailLoaded = await LoadThumbnail();
            }
            finally
            {
                _isLoading = false;
            }
        }
    }

    private async Task<bool> LoadThumbnail()
    {
        while (true)
        {
            try
            {
                using var response = await _apiService.GetWithRetryAsync($"api/thumbnails/{ThumbnailId}");

                if (!response.IsSuccessStatusCode)
                {
                    if (await ErrorPresenter.ShowLoadFailureAsync(this, response, "load the thumbnail"))
                        continue;

                    return false;
                }

                var thumbnail = await response.Content.ReadFromJsonAsync<ThumbnailResponse>();

                if (thumbnail == null)
                {
                    await DisplayAlertAsync("Error", "The server returned invalid thumbnail data.", "Close");
                    return false;
                }

                ThumbnailNameEntry.Text = thumbnail.Name;
                _thumbnailName = thumbnail.Name;
                ThumbnailPreview.Source = string.IsNullOrWhiteSpace(thumbnail.ImageUrl) ? null : thumbnail.ImageUrl;
                return true;
            }
            catch (Exception ex)
            {
                if (await ErrorPresenter.ShowLoadFailureAsync(this, ex, "load the thumbnail"))
                    continue;

                return false;
            }
        }
    }

    private async void OnSaveChangesClicked(object sender, EventArgs e)
    {
        if (_isSaving || _isDeleting)
            return;

        // Saving before the thumbnail loaded would overwrite it with blanks.
        if (!_thumbnailLoaded)
        {
            await DisplayAlertAsync(
                "Not Loaded",
                "The thumbnail hasn't loaded yet, so it can't be saved. Go back and open it again.",
                "Close");
            return;
        }

        if (string.IsNullOrWhiteSpace(ThumbnailNameEntry.Text))
        {
            await DisplayAlertAsync("Error", "Please enter a thumbnail name.", "Close");
            return;
        }

        var request = new UpdateThumbnailRequest
        {
            Name = ThumbnailNameEntry.Text.Trim()
        };

        _isSaving = true;
        SaveButton.IsEnabled = false;
        DeleteButton.IsEnabled = false;

        try
        {
            using var response = await _apiService.PutAsync($"api/thumbnails/{ThumbnailId}", request);

            if (!response.IsSuccessStatusCode)
            {
                await ErrorPresenter.ShowAsync(this, response, "save the thumbnail");
                return;
            }

            _thumbnailName = request.Name;

            await DisplayAlertAsync("Success", "Thumbnail renamed successfully.", "Close");
            await Shell.Current.GoToAsync("..");
        }
        catch (Exception ex)
        {
            // The form keeps the user's changes so they can save again.
            await ErrorPresenter.ShowAsync(this, ex, "save the thumbnail", mayHaveSucceeded: true);
        }
        finally
        {
            _isSaving = false;
            SaveButton.IsEnabled = true;
            DeleteButton.IsEnabled = true;
        }
    }

    // Media and playlists using this thumbnail are kept; the server clears
    // their reference so they show their default artwork.
    private async void OnDeleteThumbnailClicked(object sender, EventArgs e)
    {
        if (_isSaving || _isDeleting)
            return;

        if (!_thumbnailLoaded)
        {
            await DisplayAlertAsync(
                "Not Loaded",
                "The thumbnail hasn't loaded yet, so it can't be deleted. Go back and open it again.",
                "Close");
            return;
        }

        _isDeleting = true;
        DeleteButton.IsEnabled = false;
        SaveButton.IsEnabled = false;

        try
        {
            bool deleted = await DeletionPrompt.ConfirmAndDeleteAsync(
                this,
                _apiService,
                $"api/thumbnails/{ThumbnailId}",
                "thumbnail",
                _thumbnailName,
                "Media and playlists using it will be kept and show their default artwork instead.");

            // The page that opened the editor reloads when it reappears.
            if (deleted)
                await Shell.Current.GoToAsync("..");
        }
        finally
        {
            _isDeleting = false;
            DeleteButton.IsEnabled = true;
            SaveButton.IsEnabled = true;
        }
    }
}
