using FiloMediaPlayer.DTOs;
using System.Net.Http.Json;

namespace FiloMediaPlayer.Pages;

/// <summary>
/// Lists the user's thumbnails and opens <see cref="EditThumbnailPage"/>.
/// Reloads whenever it appears, so a rename or delete in the editor shows
/// up on return.
/// </summary>
public partial class ShowThumbnailsPage : ContentPage
{
    private const string NoThumbnailsText =
        "No thumbnails yet.\nUpload one from the home screen to get started.";
    private const string NoMatchesText = "No thumbnails match your search.";

    private readonly FiloApiService _apiService;
    private List<ThumbnailResponse> _thumbnails = new();
    private bool _isLoading;

    public ShowThumbnailsPage(FiloApiService apiService)
    {
        InitializeComponent();
        _apiService = apiService;
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();

        if (_isLoading)
            return;

        _isLoading = true;

        try
        {
            await LoadThumbnails();
        }
        finally
        {
            _isLoading = false;
        }
    }

    private async Task LoadThumbnails()
    {
        // On failure the thumbnails already shown stay visible.
        while (true)
        {
            try
            {
                using var response = await _apiService.GetWithRetryAsync("api/thumbnails");

                if (!response.IsSuccessStatusCode)
                {
                    if (await ErrorPresenter.ShowLoadFailureAsync(this, response, "load your thumbnails"))
                        continue;

                    return;
                }

                var thumbnails = await response.Content
                    .ReadFromJsonAsync<List<ThumbnailResponse>>();

                if (thumbnails == null)
                {
                    throw new InvalidOperationException(
                        "The server returned an invalid thumbnail response.");
                }

                _thumbnails = thumbnails
                    .OrderBy(t => t.Name, StringComparer.CurrentCultureIgnoreCase)
                    .ToList();

                // Keep the user's search when returning from the editor.
                ApplySearch();
                return;
            }
            catch (Exception ex)
            {
                if (!await ErrorPresenter.ShowLoadFailureAsync(this, ex, "load your thumbnails"))
                    return;
            }
        }
    }

    private void OnSearchThumbnailsTextChanged(object sender, TextChangedEventArgs e) => ApplySearch();

    private void ApplySearch()
    {
        var typedText = SearchThumbnails.Text;

        if (string.IsNullOrWhiteSpace(typedText))
        {
            EmptyStateLabel.Text = NoThumbnailsText;
            ThumbnailUiCollection.ItemsSource = _thumbnails;
            return;
        }

        EmptyStateLabel.Text = NoMatchesText;
        ThumbnailUiCollection.ItemsSource = _thumbnails
            .Where(t => t.Name.Contains(typedText.Trim(), StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    private async void OnThumbnailTapped(object sender, TappedEventArgs e)
    {
        if (sender is Label label && label.BindingContext is ThumbnailResponse thumbnail)
            await OpenEditorAsync(thumbnail);
    }

    private async void OnEditThumbnailClicked(object sender, EventArgs e)
    {
        if (sender is Button button && button.BindingContext is ThumbnailResponse thumbnail)
            await OpenEditorAsync(thumbnail);
    }

    private static Task OpenEditorAsync(ThumbnailResponse thumbnail) =>
        Shell.Current.GoToAsync(
            nameof(EditThumbnailPage),
            new Dictionary<string, object> { { "ThumbnailId", thumbnail.ThumbnailId } });
}
