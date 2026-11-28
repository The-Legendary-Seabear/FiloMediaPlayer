
using CommunityToolkit.Maui.Core;
using CommunityToolkit.Maui.Views;
using FiloMediaPlayer.Components;
using FiloMediaPlayer.DTOs;
using FiloMediaPlayer.Models.Bookmarks;
using FiloMediaPlayer.Services;
using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.Http.Json;

namespace FiloMediaPlayer.Pages;

public partial class PlaybackPage : ContentPage, IQueryAttributable
{
    public int MediaFileId { get; private set; }
    public int PlaylistId { get; private set; }
    private readonly FiloApiService _apiService;
    private readonly Random _random = new Random();
    private bool _isLoopEnabled = false;
    private bool _isPlaying = true;
    private bool _isSeeking = false;
    private PlaybackMediaResponse? _currentPlaybackMedia;
    private PlaybackMode _currentPlaybackMode = PlaybackMode.Normal;
    private BookmarkEditorPage? _bookmarkEditor;

    List<int> _playlistOrder = new();
    List<int> _playbackTimeline = new();
    int _currentIndex;
    private int _liveIndex;
    private bool _playbackInitialized = false;
    private readonly BookmarkTimelineDrawable _bookmarkTimelineDrawable = new();
    private List<BookmarkResponse> _timelineBookmarks = new();

    // Moves automatic advancement (MediaEnded) onto the UI thread and drops
    // stale, overlapping or duplicate ends. See AutoAdvanceCoordinator.
    private readonly Playback.AutoAdvanceCoordinator _autoAdvance = new(
        work => MainThread.BeginInvokeOnMainThread(async () =>
        {
            try
            {
                await work();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Playback: automatic advance failed: {ex}");
            }
        }),
        message => Debug.WriteLine($"Playback: {message}"));

    public enum PlaybackMode
    {
        Normal,
        ShuffleAll,
        RandomNoRepeat,
        TrueRandom
    }

    public enum PlaylistSortMode
    {
        PlaylistOrder,
        AlphabeticalAscending,
        AlphabeticalDescending,
        Reverse
    }

    public PlaybackPage(FiloApiService apiService)
    {
        InitializeComponent();

        MediaPlayer.PropertyChanged += (sender, e) =>
        {
            if (e.PropertyName == nameof(MediaPlayer.CurrentState))
            {
                System.Diagnostics.Debug.WriteLine(
                    $"MediaElement state: {MediaPlayer.CurrentState}"
                );
            }
        };

        BookmarkTimelineGraphics.Drawable = _bookmarkTimelineDrawable;
        _apiService = apiService;

        BookmarkPanel.SeekRequested += async (sender, seconds) =>
        {
            await SeekPlayerAsync(
                TimeSpan.FromSeconds(seconds));
        };

        Unloaded += OnPageUnloaded;

        BookmarkPanel.AddRequested += (sender, e) => OpenBookmarkEditor();

        BookmarkPanel.OptionsRequested += async (sender, bookmark) =>
        {
            await ShowBookmarkOptionsAsync(bookmark);
        };
    }


    private async Task ShowBookmarkOptionsAsync(BookmarkResponse bookmark)
    {
        string action = await DisplayActionSheetAsync(
            bookmark.Title,
            "Cancel",
            null,
            "Edit",
            "Delete");

        switch (action)
        {
            case "Edit":
                OpenBookmarkEditor(bookmark);
                break;

            case "Delete":
                await DeleteBookmarkAsync(bookmark);
                break;
        }
    }

    private void OpenBookmarkEditor(BookmarkResponse? bookmark = null)
    {
        if (MediaFileId <= 0 || _currentPlaybackMedia == null)
            return;

        // Prevent editing a bookmark from a different media file.
        if (bookmark != null && bookmark.MediaFileId != MediaFileId)
            return;

        BookmarkPanel.Collapse();

        // Close an existing editor before opening another.
        if (_bookmarkEditor != null)
            CloseBookmarkEditor();

        double position = MediaPlayer.Position.TotalSeconds;
        double duration = MediaPlayer.Duration.TotalSeconds;

        if (!double.IsFinite(position) || position < 0)
            position = 0;

        if (!double.IsFinite(duration) || duration < 0)
            duration = 0;

        var editor = new BookmarkEditorPage(
            _apiService,
            MediaFileId,
            position,
            duration,
            bookmark);

        editor.PlaybackPositionProvider =
            () => MediaPlayer.Position.TotalSeconds;

        editor.CancelRequested += OnBookmarkEditorCancelRequested;
        editor.BookmarkSaved += OnBookmarkEditorSaved;

        _bookmarkEditor = editor;

        BookmarkEditorHost.Content = editor;
        BookmarkEditorContainer.IsVisible = true;
    }


    private async Task DeleteBookmarkAsync(BookmarkResponse bookmark)
    {
        // Confirm before deleting anything.
        bool confirmed = await DisplayAlertAsync(
            "Delete Bookmark",
            $"Are you sure you want to delete '{bookmark.Title}'?",
            "Delete",
            "Cancel");

        if (!confirmed)
            return;

        // Protect against deleting an item from another media file.
        if (bookmark.MediaFileId != MediaFileId)
            return;

        int mediaId = MediaFileId;

        try
        {
            using var response = await _apiService.DeleteAsync(
                $"api/media-bookmarks/{bookmark.MediaBookmarkId}");

            if (!response.IsSuccessStatusCode)
            {
                string error = await response.Content.ReadAsStringAsync();

                Debug.WriteLine($"Bookmark deletion failed: {error}");

                await ShowPlaybackAlertAsync(
                    "Delete Failed",
                    "Unable to delete the bookmark.");

                return;
            }

            // Refresh only if we're still viewing the same media.
            if (mediaId == MediaFileId)
            {
                await LoadBookmarks();
            }
        }
        catch (UnauthorizedAccessException)
        {
            await ShowPlaybackAlertAsync(
                "Session Expired",
                "Please log in again.");
        }
        catch (HttpRequestException)
        {
            await ShowPlaybackAlertAsync(
                "Connection Error",
                "Unable to contact the server.");
        }
        catch (TaskCanceledException)
        {
            await ShowPlaybackAlertAsync(
                "Connection Timeout",
                "The deletion request timed out.");
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Bookmark deletion error: {ex}");

            await ShowPlaybackAlertAsync(
                "Delete Error",
                "An unexpected error occurred while deleting the bookmark.");
        }
    }


    private void CloseBookmarkEditor()
    {
        if (_bookmarkEditor == null)
            return;

        _bookmarkEditor.CancelRequested -= OnBookmarkEditorCancelRequested;
        _bookmarkEditor.BookmarkSaved -= OnBookmarkEditorSaved;
        _bookmarkEditor.PlaybackPositionProvider = null;

        BookmarkEditorContainer.IsVisible = false;
        BookmarkEditorHost.Content = null;
        _bookmarkEditor = null;
    }

    private void OnBookmarkEditorCancelRequested(object? sender, EventArgs e)
    {
        CloseBookmarkEditor();
    }

    private async void OnBookmarkEditorSaved(object? sender, EventArgs e)
    {
        // Ignore completion from an editor belonging to old media.
        if (!ReferenceEquals(sender, _bookmarkEditor))
            return;

        CloseBookmarkEditor();
        await LoadBookmarks();
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();

        _owningSection ??= FindOwningShellSection();

        // Only possible if a released page is shown again: start over.
        if (_playerReleased)
        {
            _playerReleased = false;
            _playbackInitialized = false;
        }

        // Opening and closing modals can trigger OnAppearing again.
        // Do not reload playback or destroy the bookmark editor.
        if (_playbackInitialized)
            return;

        _playbackInitialized = true;

        try
        {
            bool initialized = await LoadPlaylistOrder();

            if (!initialized)
            {
                _playbackInitialized = false;
                return;
            }

            bool loaded = await LoadPlaybackMedia();

            if (!loaded)
            {
                _playbackInitialized = false;
            }
        }
        catch
        {
            _playbackInitialized = false;
            throw;
        }
    }

    public void ApplyQueryAttributes(IDictionary<string, object> query)
    {
        if (query.TryGetValue("MediaFileId", out var mediaData))
        {
            MediaFileId = (int)mediaData;
        }

        if (query.TryGetValue("PlaylistId", out var playlistData))
        {
            PlaylistId = (int)playlistData;
        }

        if (query.TryGetValue("PlaylistOrder", out var order))
        {
            _playlistOrder = (List<int>)order;
        }
    }



    // Every track load goes through here (initial, Next, Previous, loop and
    // automatic advance), on the UI thread.
    private async Task<bool> LoadPlaybackMedia()
    {
        if (!MainThread.IsMainThread)
            Debug.WriteLine("Playback: WARNING LoadPlaybackMedia called off the UI thread.");

        _autoAdvance.BeginLoad();

        try
        {
            return await LoadPlaybackMediaCore();
        }
        finally
        {
            _autoAdvance.EndLoad();
        }
    }

    private async Task<bool> LoadPlaybackMediaCore()
    {
        // Never leave an editor tied to the previous song/video open.
        CloseBookmarkEditor();
        _currentPlaybackMedia = null;

        try
        {
            BookmarkPanel.SetBookmarks(new List<BookmarkResponse>());
            _bookmarkTimelineDrawable.Bookmarks = Array.Empty<BookmarkResponse>();

            _bookmarkTimelineDrawable.DurationSeconds = 0;

            BookmarkTimelineGraphics.Invalidate();
            using var response = await _apiService.GetWithRetryAsync(
                $"api/media/{MediaFileId}/playback");

            if (!response.IsSuccessStatusCode)
            {
                await ShowPlaybackAlertAsync(
                    "Playback Error",
                    "Unable to retrieve media information.");

                return false;
            }

            var playbackMedia = await response.Content
                .ReadFromJsonAsync<PlaybackMediaResponse>();

            Debug.WriteLine(
    $"Normalization: Media ID = {playbackMedia?.MediaFileId}");

            Debug.WriteLine(
                $"Normalization: API gain = " +
                $"{playbackMedia?.NormalizationGainDb?.ToString("F2") ?? "Not analyzed"} dB");

            if (playbackMedia == null ||
                string.IsNullOrWhiteSpace(playbackMedia.PlaybackUrl))
            {
                await ShowPlaybackAlertAsync(
                    "Playback Error",
                    "The server returned invalid playback information.");

                return false;
            }

            // The page was left while the request was in flight.
            if (_playerReleased)
                return false;

            // Default: the presigned URL, exactly as before.
            MediaSource playbackSource = playbackMedia.PlaybackUrl;
            string? sourceLabel = null;

#if DEBUG
            (playbackSource, sourceLabel) =
                await PrepareDiagnosticSourceAsync(playbackMedia, playbackSource);

            if (_playerReleased)
                return false;
#endif

            await MainThread.InvokeOnMainThreadAsync(() =>
            {
                BindingContext = playbackMedia;

                MediaThumbnail.IsVisible =
                    playbackMedia.ContentType?.StartsWith(
                        "audio/",
                        StringComparison.OrdinalIgnoreCase) == true;


                _currentNormalizationGainDb =
                    playbackMedia.NormalizationGainDb is double gain
                    && double.IsFinite(gain)
                        ? gain
                        : 0.0;

#if WINDOWS
    UpdateWindowsNormalizationGain();
#endif

#if WINDOWS
                InspectWindowsPlayer(_currentNormalizationGainDb);

                _diagnostics?.BeginTrack(
                    playbackMedia.MediaFileId,
                    playbackMedia.ContentType,
                    playbackMedia.PlaybackUrl,
                    sourceLabel);
#endif

                MediaPlayer.Source = playbackSource;
                _autoAdvance.SourceAssigned();

                //MediaPlayer.Source = MediaSource.FromFile(@"C:\Users\akohn\Downloads\Elden Ring - Putrescent Knight.mov");
            });

            Debug.WriteLine(
    $"Normalization: API gain = " +
    $"{playbackMedia?.NormalizationGainDb?.ToString("F2") ?? "Not analyzed"} dB");

            _currentPlaybackMedia = playbackMedia;
            await LoadBookmarks();
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            await ShowPlaybackAlertAsync(
                "Session Expired",
                "Please log in again.");
        }
        catch (HttpRequestException)
        {
            await ShowPlaybackAlertAsync(
                "Connection Error",
                "Unable to contact the server.");
        }
        catch (TaskCanceledException)
        {
            await ShowPlaybackAlertAsync(
                "Connection Timeout",
                "The playback request timed out.");
        }
        catch (Exception ex)
        {
            Debug.WriteLine(
                $"Playback loading error (HRESULT 0x{ex.HResult:X8}, " +
                $"{(MainThread.IsMainThread ? "UI" : "worker")} thread): {ex}");

            await ShowPlaybackAlertAsync(
                "Playback Error",
                "Unable to load this media.");
        }
        return false;
    }



    private void OnPlayPauseClicked(object sender, EventArgs e)
    {
        if (_isPlaying)
        {
            MediaPlayer.Pause();
            _isPlaying = false;
            PlayPauseButton.Text = "Play";
        }
        else
        {
            MediaPlayer.Play();
            _isPlaying = true;
            PlayPauseButton.Text = "Pause";
        }
    }

    private void OnVolumeChanged(object sender, ValueChangedEventArgs e)
    {
        MediaPlayer.Volume = e.NewValue;
    }


    private async void OnNormalizationToggled(object sender, ToggledEventArgs e)
    {
        _normalizationEnabled = e.Value;

        Debug.WriteLine(
            $"Normalization: {(_normalizationEnabled ? "ON" : "OFF")}");

#if WINDOWS
        UpdateWindowsNormalizationGain();
        await FlushWindowsAudioPipelineAsync();
#endif
    }


    private void OnMediaOpened(object sender, EventArgs e)
    {
        MainThread.BeginInvokeOnMainThread(() =>
        {
            if (_playerReleased)
                return;

#if DEBUG
            // The previous experimental source is no longer being read.
            _sourceExperiment?.ReleaseRetired();
#endif

            PlaybackSlider.Maximum = MediaPlayer.Duration.TotalSeconds;
            _bookmarkTimelineDrawable.DurationSeconds = MediaPlayer.Duration.TotalSeconds;
            BookmarkTimelineGraphics.Invalidate();
            TotalTimeLabel.Text = $"{(int)MediaPlayer.Duration.TotalMinutes}:{MediaPlayer.Duration.Seconds:D2}";



            MediaPlayer.Play();
            _isPlaying = true;
            PlayPauseButton.Text = "Pause";
        });
    }

    // Raised on a Media Foundation worker thread, never the UI thread. The
    // advance itself runs on the UI thread, like the Next button.
    private void OnMediaEnded(object sender, EventArgs e)
    {
        if (_playerReleased)
            return;

        _autoAdvance.OnMediaEnded(async () =>
        {
            if (_playerReleased)
                return;

            if (_isLoopEnabled)
            {
                await LoadPlaybackMedia();
            }
            else
            {
                await MoveToNextSong();
            }
        });
    }

    private async void OnNextClicked(object sender, EventArgs e)
    {
        if (_isLoopEnabled)
        {
            _isLoopEnabled = false;
            LoopButton.Text = "Loop";
        }

        await MoveToNextSong();
    }

    private async void OnPreviousClicked(object sender, EventArgs e)
    {
        if (_playlistOrder.Count == 0 || _playbackTimeline.Count == 0)
            return;

        var previousMediaId = MediaFileId;
        var previousIndex = _currentIndex;
        var previousLiveIndex = _liveIndex;
        var previousTimeline = new List<int>(_playbackTimeline);

        if (_currentIndex > 0)
        {
            _currentIndex--;
        }

        else
        {
            if (_currentPlaybackMode == PlaybackMode.Normal)
            {
                var index = _playlistOrder.IndexOf(MediaFileId);
                if (index == 0)
                {
                    var endMediaId = _playlistOrder.Last();
                    _playbackTimeline.Insert(0, endMediaId);
                }
                else
                {
                    var prevMedia = _playlistOrder[index - 1];
                    _playbackTimeline.Insert(0, prevMedia);
                }
                _liveIndex++;
            }

            else if (_currentPlaybackMode == PlaybackMode.RandomNoRepeat)
            {
                if (_currentIndex > 0)
                {
                    _currentIndex--;
                }
                else
                {
                    return;
                }
            }

            else if (_currentPlaybackMode == PlaybackMode.ShuffleAll)
            {
                if (_currentIndex > 0)
                {
                    _currentIndex--;
                }
                else
                {
                    return;
                }
            }

            else if (_currentPlaybackMode == PlaybackMode.TrueRandom)
            {
                if (_currentIndex > 0)
                {
                    _currentIndex--;
                }
                else
                {
                    return;
                }
            }
        }

        MediaFileId = _playbackTimeline[_currentIndex];

        bool loaded = await LoadPlaybackMedia();

        if (!loaded)
        {
            MediaFileId = previousMediaId;
            _currentIndex = previousIndex;
            _liveIndex = previousLiveIndex;
            _playbackTimeline = previousTimeline;
        }

        UpdatePreviousButtonState();
    }

    private async Task MoveToNextSong()
    {
        if (_playlistOrder.Count == 0 || _playbackTimeline.Count == 0)
            return;

        var previousMediaId = MediaFileId;
        var previousIndex = _currentIndex;
        var previousLiveIndex = _liveIndex;
        var previousTimeline = new List<int>(_playbackTimeline);

        if (_currentPlaybackMode == PlaybackMode.Normal)
        {
            _currentIndex++;
            if (_currentIndex > _liveIndex)
            {
                _liveIndex = _currentIndex;
            }
            if (_currentIndex >= _playbackTimeline.Count)
            {
                for (int i = 0; i < _playlistOrder.Count; i++)
                {
                    _playbackTimeline.Add(_playlistOrder[i]);
                }
            }
        }

        else if (_currentPlaybackMode == PlaybackMode.RandomNoRepeat)
        {
            if (_currentIndex >= _liveIndex)
            {
                BuildRandomNoRepeatFuture();
            }

            _currentIndex++;

            if (_currentIndex > _liveIndex)
            {
                _liveIndex = _currentIndex;
            }
        }

        else if (_currentPlaybackMode == PlaybackMode.ShuffleAll)
        {
            if (_currentIndex >= _playbackTimeline.Count - 1)
            {
                BuildShuffleAllFuture();
            }

            _currentIndex++;

            if (_currentIndex > _liveIndex)
            {
                _liveIndex = _currentIndex;
            }
        }

        else if (_currentPlaybackMode == PlaybackMode.TrueRandom)
        {
            if (_currentIndex >= _playbackTimeline.Count - 1)
            {
                BuildTrueRandomFuture();
            }

            _currentIndex++;

            if (_currentIndex > _liveIndex)
            {
                _liveIndex = _currentIndex;
            }
        }


        MediaFileId = _playbackTimeline[_currentIndex];

        bool loaded = await LoadPlaybackMedia();

        if (!loaded)
        {
            // Restore the state from before Next was pressed.
            MediaFileId = previousMediaId;
            _currentIndex = previousIndex;
            _liveIndex = previousLiveIndex;
            _playbackTimeline = previousTimeline;
        }

        UpdatePreviousButtonState();

    }

    private void OnPositionChanged(object sender, MediaPositionChangedEventArgs e)
    {
        if (!_isSeeking)
        {
            MainThread.BeginInvokeOnMainThread(() =>
            {
                var current = MediaPlayer.Position.TotalSeconds;
                PlaybackSlider.Value = current;
                CurrentTimeLabel.Text = $"{(int)MediaPlayer.Position.TotalMinutes}:{MediaPlayer.Position.Seconds:D2}";
                _bookmarkEditor?.UpdateCurrentPosition(current);
            });
        }
    }

    private void OnSeekStarted(object sender, EventArgs e)
    {
        _isSeeking = true;
        BookmarkHoverPreview.IsVisible = false;
    }

    private async void OnSeekCompleted(object sender, EventArgs e)
    {
        var newPosition = TimeSpan.FromSeconds(PlaybackSlider.Value);
        await SeekPlayerAsync(newPosition);
        _isSeeking = false;
        _bookmarkEditor?.UpdateCurrentPosition(MediaPlayer.Position.TotalSeconds);
    }


    private async Task<bool> LoadPlaylistOrder()
    {
        if (_playlistOrder.Count == 0)
        {
            try
            {
                using var response = await _apiService.GetWithRetryAsync(
                    $"api/playlists/{PlaylistId}/media");

                if (!response.IsSuccessStatusCode)
                {
                    await ShowPlaybackAlertAsync(
                        "Error",
                        "Unable to retrieve the playlist order.");
                    return false;
                }

                var media = await response.Content
                    .ReadFromJsonAsync<List<MediaResponse>>();

                if (media == null)
                {
                    await ShowPlaybackAlertAsync(
                        "Error",
                        "The server returned invalid playlist data.");
                    return false;
                }

                _playlistOrder = media
                    .Select(m => m.MediaFileId)
                    .ToList();
            }
            catch (UnauthorizedAccessException)
            {
                await ShowPlaybackAlertAsync(
                    "Session Expired",
                    "Please log in again.");
                return false;
            }
            catch (HttpRequestException)
            {
                await ShowPlaybackAlertAsync(
    "Connection Error",
    "Unable to contact the server.");
                return false;
            }
            catch (TaskCanceledException)
            {
                await ShowPlaybackAlertAsync(
                    "Connection Timeout",
                    "The playlist request timed out.");
                return false;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Playlist order error: {ex}");

                await ShowPlaybackAlertAsync(
                    "Error",
                    "Unable to initialize the playlist.");
                return false;
            }
        }

        int startIndex = _playlistOrder.IndexOf(MediaFileId);

        if (startIndex < 0)
        {
            await ShowPlaybackAlertAsync(
                "Playback Error",
                "The selected media was not found in the playlist.");

            return false;
        }

        _playbackTimeline.Clear();
        _currentIndex = 0;
        _liveIndex = 0;

        for (int i = startIndex; i < _playlistOrder.Count; i++)
        {
            _playbackTimeline.Add(_playlistOrder[i]);
        }

        UpdatePreviousButtonState();

        return true;
    }


    private void OnPlaybackModeChanged(object sender, EventArgs e)
    {
        if (_playbackTimeline.Count == 0)
        {
            return;
        }
        switch (PlaybackModePicker.SelectedItem?.ToString())
        {
            case "Normal":
                BuildNormalFuture();
                _currentPlaybackMode = PlaybackMode.Normal;
                break;

            case "Shuffle All":
                BuildShuffleAllFuture();
                _currentPlaybackMode = PlaybackMode.ShuffleAll;
                break;

            case "Random No Repeat":
                BuildRandomNoRepeatFuture();
                _currentPlaybackMode = PlaybackMode.RandomNoRepeat;
                break;

            case "True Random":
                BuildTrueRandomFuture();
                _currentPlaybackMode = PlaybackMode.TrueRandom;
                break;
        }
        UpdatePreviousButtonState();
        Debug.Print($"Playback mode: {_currentPlaybackMode}");
    }

    private void BuildShuffleAllFuture()
    {
        var startIndex = _liveIndex + 1;
        var numToRemove = _playbackTimeline.Count - startIndex;
        _playbackTimeline.RemoveRange(startIndex, numToRemove);

        var shuffled = new List<int>(_playlistOrder);

        for (int i = shuffled.Count - 1; i > 0; i--)
        {
            var randomIndex = _random.Next(0, i + 1);

            var stored = shuffled[i];
            shuffled[i] = shuffled[randomIndex];
            shuffled[randomIndex] = stored;
        }

        if (shuffled.Count > 1 && shuffled[0] == _playbackTimeline[_liveIndex])
        {
            var swapIndex = _random.Next(1, shuffled.Count);

            var stored = shuffled[0];
            shuffled[0] = shuffled[swapIndex];
            shuffled[swapIndex] = stored;
        }

        for (int i = 0; i < shuffled.Count; i++)
        {
            _playbackTimeline.Add(shuffled[i]);
        }


    }

    private void BuildNormalFuture()
    {
        var startIndex = _liveIndex + 1;
        var numToRemove = _playbackTimeline.Count - startIndex;
        _playbackTimeline.RemoveRange(startIndex, numToRemove);

        var liveMediaId = _playbackTimeline[_liveIndex];
        var playlistIndex = _playlistOrder.IndexOf(liveMediaId);

        var remainingMedia = new List<int>(_playlistOrder);
        remainingMedia.RemoveRange(0, playlistIndex + 1);

        _playbackTimeline.AddRange(remainingMedia);
    }

    private void BuildRandomNoRepeatFuture()
    {
        var startIndex = _liveIndex + 1;
        var numToRemove = _playbackTimeline.Count - startIndex;
        _playbackTimeline.RemoveRange(startIndex, numToRemove);

        var currentMedia = _playbackTimeline[_liveIndex];


        if (_playlistOrder.Count > 1)
        {
            var possibleMedia = _playlistOrder.Where(mediaId => mediaId != currentMedia).ToList();
            var randomIndex = _random.Next(0, possibleMedia.Count);
            var randomMedia = possibleMedia[randomIndex];
            _playbackTimeline.Add(randomMedia);
            Debug.Print($"RandomNoRepeat generated: {randomMedia}");
            Debug.Print($"Timeline: {string.Join(", ", _playbackTimeline)}");
            Debug.Print($"CurrentIndex: {_currentIndex}");
            Debug.Print($"LiveIndex: {_liveIndex}");
        }
        else
        {
            _playbackTimeline.Add(currentMedia);
        }

    }

    private void BuildTrueRandomFuture()
    {
        var startIndex = _liveIndex + 1;
        var numToRemove = _playbackTimeline.Count - startIndex;
        _playbackTimeline.RemoveRange(startIndex, numToRemove);

        var randomIndex = _random.Next(0, _playlistOrder.Count());
        var randomMedia = _playlistOrder[randomIndex];
        _playbackTimeline.Add(randomMedia);

    }

    private void UpdatePreviousButtonState()
    {
        if (_currentPlaybackMode == PlaybackMode.Normal)
        {
            PreviousButton.IsEnabled = true;
        }
        else
        {
            PreviousButton.IsEnabled = _currentIndex > 0;
        }
    }

    private void OnLoopButtonClicked(object sender, EventArgs e)
    {
        _isLoopEnabled = !_isLoopEnabled;
        LoopButton.Text = _isLoopEnabled ? "Loop On" : "Loop";
    }


    private Task ShowPlaybackAlertAsync(string title, string message)
    {
        return MainThread.InvokeOnMainThreadAsync(
            () => DisplayAlertAsync(title, message, "OK"));
    }

    private async Task LoadBookmarks()
    {
        int mediaId = MediaFileId;

        try
        {
            using var response = await _apiService.GetWithRetryAsync(
                $"api/media-bookmarks/media/{mediaId}");

            if (!response.IsSuccessStatusCode)
            {
                Debug.WriteLine(
                    $"Failed to load bookmarks: {response.StatusCode}");
                return;
            }

            var bookmarks = await response.Content
                .ReadFromJsonAsync<List<BookmarkResponse>>();

            if (mediaId != MediaFileId)
                return;

            var loadedBookmarks = bookmarks ?? new List<BookmarkResponse>();
            _timelineBookmarks = loadedBookmarks;
            BookmarkPanel.SetBookmarks(loadedBookmarks);

            _bookmarkTimelineDrawable.Bookmarks = loadedBookmarks;
            BookmarkTimelineGraphics.Invalidate();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Bookmark loading error: {ex}");
        }
    }


    private void OnBookmarkTimelinePointerMoved(
        object sender,
        PointerEventArgs e)
    {
        if (_isSeeking || _timelineBookmarks.Count == 0)
        {
            BookmarkHoverPreview.IsVisible = false;
            return;
        }

        double duration = MediaPlayer.Duration.TotalSeconds;
        double width = BookmarkTimelineGraphics.Width;

        if (!double.IsFinite(duration) || duration <= 0 ||
            !double.IsFinite(width) || width <= 0)
        {
            BookmarkHoverPreview.IsVisible = false;
            return;
        }

        var pointer = e.GetPosition(BookmarkTimelineGraphics);

        if (pointer == null)
        {
            BookmarkHoverPreview.IsVisible = false;
            return;
        }

        double mouseX = pointer.Value.X;

        if (mouseX < 0 || mouseX > width)
        {
            BookmarkHoverPreview.IsVisible = false;
            return;
        }

        // Same zero-inset mapping as the drawable.
        double GetX(double seconds)
        {
            return Math.Clamp(seconds / duration, 0, 1) * width;
        }

        BookmarkResponse? hoveredBookmark = null;
        double closestDistance = double.MaxValue;

        const double pointTolerance = 8;

        // Check point bookmarks first.
        foreach (var bookmark in _timelineBookmarks)
        {
            if (bookmark.EndSeconds.HasValue ||
                !double.IsFinite(bookmark.StartSeconds))
                continue;

            double bookmarkX = GetX(bookmark.StartSeconds);
            double distance = Math.Abs(mouseX - bookmarkX);

            if (distance <= pointTolerance &&
                distance < closestDistance)
            {
                hoveredBookmark = bookmark;
                closestDistance = distance;
            }
        }

        // Otherwise, check section ranges.
        if (hoveredBookmark == null)
        {
            foreach (var bookmark in _timelineBookmarks)
            {
                if (!bookmark.EndSeconds.HasValue)
                    continue;

                double start = bookmark.StartSeconds;
                double end = bookmark.EndSeconds.Value;

                if (!double.IsFinite(start) ||
                    !double.IsFinite(end) ||
                    end <= start)
                    continue;

                if (mouseX >= GetX(start) &&
                    mouseX <= GetX(end))
                {
                    hoveredBookmark = bookmark;
                    break;
                }
            }
        }

        if (hoveredBookmark == null)
        {
            BookmarkHoverPreview.IsVisible = false;
            return;
        }

        string startTime =
            FormatBookmarkTime(hoveredBookmark.StartSeconds);

        string timeText = hoveredBookmark.EndSeconds.HasValue
            ? $"{startTime} – {FormatBookmarkTime(hoveredBookmark.EndSeconds.Value)}"
            : startTime;

        BookmarkHoverLabel.Text =
            $"{hoveredBookmark.Title} ({timeText})";

        BookmarkHoverPreview.IsVisible = true;
    }

    private void OnBookmarkTimelinePointerExited(
        object sender,
        PointerEventArgs e)
    {
        BookmarkHoverPreview.IsVisible = false;
    }

    private static string FormatBookmarkTime(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds < 0)
            seconds = 0;

        return TimeSpan.FromSeconds(Math.Floor(seconds))
            .ToString(@"hh\:mm\:ss");
    }

    // All app-initiated seeks go through here so the diagnostics can tell
    // seek-induced buffering apart from real stalls.
    private Task SeekPlayerAsync(TimeSpan position)
    {
#if WINDOWS
        _diagnostics?.NoteSeekRequested();
#endif
        return MediaPlayer.SeekTo(position);
    }


    //-----------------------------------------LIFETIME-----------------------------------------

    // The MediaElement is not cleaned up automatically on Windows: the
    // native player (and its HTTP download) outlives the page unless the
    // handler is disconnected. It is released only when this page is
    // genuinely removed from navigation, never when it is merely covered
    // by another page, so navigating back to it keeps playback intact.

    private bool _playerReleased;
    private ShellSection? _owningSection;
    private Shell? _navigatedSubscription;

    protected override void OnNavigatedTo(NavigatedToEventArgs args)
    {
        base.OnNavigatedTo(args);

        _owningSection ??= FindOwningShellSection();

        // We are the visible page again: no removal pending.
        UnsubscribeFromShellNavigated();
    }

    protected override void OnNavigatedFrom(NavigatedFromEventArgs args)
    {
        base.OnNavigatedFrom(args);

        // The navigation stack may not be final yet, so check now and again
        // after Shell reports the navigation as complete.
        if (ReleasePlayerIfRemoved("navigated from"))
            return;

        SubscribeToShellNavigated();
    }

    private void OnShellNavigated(object? sender, ShellNavigatedEventArgs e)
    {
        ReleasePlayerIfRemoved($"shell navigated ({e.Source})");
    }

    private void OnPageUnloaded(object? sender, EventArgs e)
    {
        // Covers removals without a navigation event on this page, such as
        // the Shell being replaced at logout. A merely covered page is
        // still in its section's stack and is left alone.
        ReleasePlayerIfRemoved("unloaded");
    }

    private void SubscribeToShellNavigated()
    {
        if (_navigatedSubscription != null || _playerReleased)
            return;

        var shell = Shell.Current;

        if (shell == null)
            return;

        shell.Navigated += OnShellNavigated;
        _navigatedSubscription = shell;
    }

    private void UnsubscribeFromShellNavigated()
    {
        if (_navigatedSubscription == null)
            return;

        _navigatedSubscription.Navigated -= OnShellNavigated;
        _navigatedSubscription = null;
    }

    private ShellSection? FindOwningShellSection()
    {
        for (Element? element = Parent; element != null; element = element.Parent)
        {
            if (element is ShellSection section)
                return section;
        }

        return null;
    }

    private bool IsRemovedFromNavigation()
    {
        if (_owningSection is { } section)
        {
            if (!section.Stack.Contains(this))
                return true;

            // Still in its section, but the section no longer belongs to a
            // Shell that is shown in a window (e.g. Shell replaced).
            Element? element = section;

            while (element != null && element is not Shell)
                element = element.Parent;

            return element is not Shell shell || shell.Window == null;
        }

        // Not hosted in Shell: removed once it has no parent and is in
        // neither navigation stack.
        return Parent == null &&
               !Navigation.NavigationStack.Contains(this) &&
               !Navigation.ModalStack.Contains(this);
    }

    private bool ReleasePlayerIfRemoved(string reason)
    {
        if (_playerReleased)
            return true;

        if (!IsRemovedFromNavigation())
            return false;

        ReleasePlayer(reason);
        return true;
    }

    // Idempotent: only the first call does anything.
    private void ReleasePlayer(string reason)
    {
        if (_playerReleased)
            return;

        _playerReleased = true;

        Debug.WriteLine($"Playback: releasing player ({reason}).");

        UnsubscribeFromShellNavigated();
        CloseBookmarkEditor();

        if (Diagnostics.PlaybackDiagnosticFlags.SkipPlayerCleanup)
        {
            // Debug-only A/B switch that reproduces the old leak.
            Debug.WriteLine(
                "Playback: player cleanup SKIPPED (FILO_DIAG_SKIP_PLAYER_CLEANUP).");
            return;
        }

#if WINDOWS
        ReleaseWindowsPlayer();
#endif

        try
        {
            MediaPlayer.Stop();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Playback: stop during release failed: {ex.Message}");
        }

        try
        {
            // Clearing the source stops the native download even if the
            // handler disconnect below does not dispose the player.
            MediaPlayer.Source = null;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Playback: clearing source failed: {ex.Message}");
        }

        try
        {
            MediaPlayer.Handler?.DisconnectHandler();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Playback: handler disconnect failed: {ex.Message}");
        }

#if DEBUG
        // After the player is gone: stop any diagnostic download and release
        // the experiment's stream or temporary file.
        _experimentCts?.Cancel();
        _sourceExperiment?.Dispose();
        _sourceExperiment = null;
#endif
    }

#if DEBUG
    private Diagnostics.DiagnosticSourceExperiment? _sourceExperiment;
    private CancellationTokenSource? _experimentCts;

    // Debug-only, opt-in (see DiagnosticSourceExperiment). Returns the
    // default source unchanged unless an experiment variable is set.
    private async Task<(MediaSource Source, string? Label)> PrepareDiagnosticSourceAsync(
        PlaybackMediaResponse media,
        MediaSource defaultSource)
    {
        if (!Diagnostics.DiagnosticSourceExperiment.AnyEnabled)
            return (defaultSource, null);

        _sourceExperiment ??= new Diagnostics.DiagnosticSourceExperiment();

        _experimentCts?.Cancel();
        _experimentCts = new CancellationTokenSource();

        try
        {
            var source = await _sourceExperiment.PrepareAsync(
                media.ContentType,
                media.PlaybackUrl,
                _experimentCts.Token);

            return (source ?? defaultSource, _sourceExperiment.CurrentLabel);
        }
        catch (OperationCanceledException)
        {
            // The page was left during the download; the caller checks.
            return (defaultSource, null);
        }
    }
#endif



    //-----------------------------------------WINDOWS-----------------------------------------------------------------------------------------------------------------------------------------


    private bool _normalizationEnabled = true;
    private double _currentNormalizationGainDb = 0.0;

#if WINDOWS
private Windows.Media.Playback.MediaPlayer?
    _normalizationNativePlayer;

private Windows.Foundation.Collections.PropertySet?
    _normalizationConfiguration;

private FiloMediaPlayer.Diagnostics.WindowsPlaybackDiagnostics?
    _diagnostics;
#endif


#if WINDOWS
private void InspectWindowsPlayer(double gainDb)
{
    var platformView = MediaPlayer.Handler?.PlatformView;

    if (platformView is not Microsoft.UI.Xaml.Controls.Grid grid)
    {
        Debug.WriteLine(
            "Normalization: Native Windows view not found.");
        return;
    }

    var playerElement = grid.Children
        .OfType<Microsoft.UI.Xaml.Controls.MediaPlayerElement>()
        .FirstOrDefault();

    var nativePlayer = playerElement?.MediaPlayer;

    if (nativePlayer == null)
    {
        Debug.WriteLine(
            "Normalization: Native MediaPlayer not found.");
        return;
    }

    _diagnostics ??= new FiloMediaPlayer.Diagnostics.WindowsPlaybackDiagnostics();
    _diagnostics.Attach(nativePlayer);

#if DEBUG
    // Experiment C: include read-ahead stream statistics in sample lines.
    _diagnostics.ExtraSampleInfo ??= () => _sourceExperiment?.CurrentStream?.GetStats().ToString();
#endif

    // Debug-only A/B switch for diagnosing buffering. Normalization stays
    // attached unless FILO_DIAG_DISABLE_NORMALIZATION_EFFECT=1 is set.
    if (FiloMediaPlayer.Diagnostics.PlaybackDiagnosticFlags.DisableNormalizationEffect)
    {
        Debug.WriteLine(
            "Normalization: Effect NOT attached (FILO_DIAG_DISABLE_NORMALIZATION_EFFECT).");
        return;
    }

    double appliedGain = _normalizationEnabled
        ? gainDb
        : 0.0;

    // If we're still using the same native player,
    // update its existing effect configuration.
    if (ReferenceEquals(nativePlayer, _normalizationNativePlayer)
        && _normalizationConfiguration != null)
    {
        UpdateWindowsNormalizationGain();
        return;
    }

    // New native player: attach a new effect.
    // The effect reads "GainDb" from this PropertySet on every audio
    // frame, so later writes to it apply during playback.
    var configuration =
        new Windows.Foundation.Collections.PropertySet
        {
            ["GainDb"] = appliedGain
        };

    try
    {
        // Optional: if the effect cannot be inserted, the media still
        // plays without normalization instead of failing.
        nativePlayer.AddAudioEffect(
            "Filo.AudioEffects.Windows.NormalizationAudioEffect",
            true,
            configuration);

        if (_normalizationNativePlayer != null)
            _normalizationNativePlayer.MediaFailed -= OnNativePlayerMediaFailed;

        nativePlayer.MediaFailed += OnNativePlayerMediaFailed;

        _normalizationNativePlayer = nativePlayer;
        _normalizationConfiguration = configuration;

        Debug.WriteLine(
            $"Normalization: Effect attached at {appliedGain:F2} dB");
    }
    catch (Exception ex)
    {
        Debug.WriteLine(
            $"Normalization: Effect activation failed: {ex}");
    }
}


private void UpdateWindowsNormalizationGain()
{
    double gain = _normalizationEnabled
        ? _currentNormalizationGainDb
        : 0.0;

    // Not attached yet: InspectWindowsPlayer creates the
    // configuration with the current gain.
    if (_normalizationConfiguration == null)
        return;

    _normalizationConfiguration["GainDb"] = gain;

    Debug.WriteLine(
        $"Normalization: Gain requested = {gain:F2} dB");
}

// Media Foundation runs the effect ahead of what is being heard
// (about 1.5 s for WAV/FLAC, about 15 s for MP3), so a new gain
// would otherwise only be audible once that buffered audio has
// played. A small backward seek discards the buffered audio and
// it is processed again with the new gain.
private async Task FlushWindowsAudioPipelineAsync()
{
    if (_normalizationConfiguration == null || _isSeeking)
        return;

    if (MediaPlayer.CurrentState is not (MediaElementState.Playing
        or MediaElementState.Paused))
        return;

    try
    {
        // Seeking to the current position is ignored, so move slightly.
        var offset = TimeSpan.FromMilliseconds(50);
        var position = MediaPlayer.Position;

        await SeekPlayerAsync(
            position > offset ? position - offset : position + offset);
    }
    catch (Exception ex)
    {
        Debug.WriteLine(
            $"Normalization: Pipeline flush failed: {ex.Message}");
    }
}

private void OnNativePlayerMediaFailed(
    Windows.Media.Playback.MediaPlayer sender,
    Windows.Media.Playback.MediaPlayerFailedEventArgs args)
{
    Debug.WriteLine(
        $"Normalization: Native player failed: {args.Error} " +
        $"(HRESULT 0x{args.ExtendedErrorCode?.HResult ?? 0:X8})");

    Debug.WriteLine(
        $"Normalization: Error message: {args.ErrorMessage}");
}

// Detaches everything this page attached to the native player. The effect
// itself is closed by Media Foundation when the player is disposed.
private void ReleaseWindowsPlayer()
{
    if (_normalizationNativePlayer != null)
    {
        try
        {
            _normalizationNativePlayer.MediaFailed -= OnNativePlayerMediaFailed;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Playback: detaching MediaFailed failed: {ex.Message}");
        }
    }

    _normalizationNativePlayer = null;
    _normalizationConfiguration = null;

    _diagnostics?.Dispose();
    _diagnostics = null;
}


#endif



}