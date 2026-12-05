using Microsoft.Maui.Storage;
using System.Net.Http.Headers;

namespace FiloMediaPlayer.Pages;

public partial class UploadMediaPage : ContentPage
{
    private FileResult? _selectedFile;
    private readonly FiloApiService _apiService;
	private string defaultFileNamePlaceHolder = "No File Selected";
    private bool _isUploading;

    // The title last filled in from a file name. While the title field still
    // holds it, picking another file replaces it; a typed title is kept.
    private string? _suggestedTitle;

    public UploadMediaPage(FiloApiService apiService)
	{
		InitializeComponent();
        _apiService = apiService;
    }

	private async void OnUploadMediaButton(object sender, EventArgs e)
	{
        if (_isUploading)
            return;

		var filePicked = await FilePicker.Default.PickAsync();
		if(filePicked == null)
		{
			await DisplayAlertAsync("File", "Please Give a valid file", "Cancel");
			return;
		}

		_selectedFile = filePicked;
		SelectedMediaName.Text = _selectedFile.FileName;

        var title = MediaTitleSuggestion.Apply(
            UserUploadedMediaName.Text, _suggestedTitle, _selectedFile.FileName);

        if (title != UserUploadedMediaName.Text)
        {
            UserUploadedMediaName.Text = title;
            _suggestedTitle = title;
        }


    }

	private async void OnFinalMediaButton(object sender, EventArgs e)
	{
        if (_isUploading)
            return;

        if (string.IsNullOrEmpty(UserUploadedMediaName.Text))
		{
			await DisplayAlertAsync("Media Name", "Please Select a valid Media Name", "Close");
			return;
		}

        if (_selectedFile == null)
        {
            await DisplayAlertAsync("File", "Please Give a valid file", "Cancel");
            return;
        }

        _isUploading = true;
		UploadMediaButton.IsEnabled = false;
        UploadStatusPanel.IsVisible = true;
        UploadActivityIndicator.IsRunning = true;

        var file = _selectedFile;
        string name = UserUploadedMediaName.Text;

        try
        {
            using var response = await _apiService.PostMultipartAsync(
                "api/media/upload",
                async () =>
                {
                    var form = new MultipartFormDataContent();
                    var fileContent = new StreamContent(await file.OpenReadAsync());

                    // Without a part Content-Type the API stored the media
                    // with an empty type, which hid its artwork during
                    // playback. The API also infers it from the extension.
                    if (MediaTypeHeaderValue.TryParse(file.ContentType, out var mediaType))
                        fileContent.Headers.ContentType = mediaType;

                    form.Add(fileContent, "file", file.FileName);
                    form.Add(new StringContent(name), "name");
                    return form;
                });

            if (!response.IsSuccessStatusCode)
            {
                // Keep the selection so the user can try again.
                await ErrorPresenter.ShowAsync(this, response, "upload the media");
                return;
            }

            await DisplayAlertAsync("Media Upload", "Finished uploading media", "Close");
            _selectedFile = null;
            UserUploadedMediaName.Text = string.Empty;
            _suggestedTitle = null;
            SelectedMediaName.Text = defaultFileNamePlaceHolder;
        }
        catch (Exception ex)
        {
            await ErrorPresenter.ShowAsync(
                this, ex, "upload the media", mayHaveSucceeded: true);
        }
        finally
        {
            _isUploading = false;
            UploadActivityIndicator.IsRunning = false;
            UploadStatusPanel.IsVisible = false;
            UploadMediaButton.IsEnabled = true;
        }
    }

}
