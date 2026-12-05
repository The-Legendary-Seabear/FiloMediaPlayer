# Filo Media Player: UI Fixes and Quality-of-Life Report

**Date:** 2026-12-01
**Branch:** `main` (all changes uncommitted, nothing deployed)

> **Note:** the working tree also contains the earlier, still uncommitted
> work for playlist, media and thumbnail deletion (`DeletionPrompt`,
> `EditThumbnailPage`, `StorageCleanupService`, the
> `AddPendingStorageDeletions` migration, and so on). This report covers
> only the UI fixes task. Files from that earlier task are listed separately
> at the end so they can be committed on their own.

---

## 1. Summary

| # | Item | Result |
|---|------|--------|
| 1 | Debug popups | Removed the `"Debug" / "Save button clicked!"` alert from `EditPlaylistPage`. No other live debug alerts exist. |
| 2 | "Login" in the sidebar after sign-in | Fixed. Home is now its own Shell section. The sidebar shows **Login** only while signed out, and **Home** plus a new **Log out** item only while signed in. |
| 3 | Auto-fill the media title on upload | Done. `Messmer the Impaler.mp3` becomes `Messmer the Impaler`. A title the user typed is never overwritten. |
| 4 | Missing playback thumbnails | **Root cause found and fixed.** Uploads were stored with an empty `ContentType`, and the playback page shows artwork only for `audio/*`. Fixed in the client upload and the API upload, and a data migration repairs existing records. |
| 5 | Blank pickers | Both the playlist sort picker and the playback mode picker now show their actual starting value. |
| 6 | All Thumbnails page | New `ShowThumbnailsPage` with image, name and search. It opens the existing `EditThumbnailPage` and refreshes on return. Entry point: **All thumbnails** on Home. |
| 7 | Feature descriptions | Added for the four playback modes (live caption and tooltip), audio normalization, grafting, and where to find conversion. |
| 8 | Back arrow | Found one clear problem: Home had a back arrow leading to the login form. It was fixed as part of item 2. No other changes were made. |

---

## 2. Significant changes

### 2.1 Debug popups (item 1)

- Removed `await DisplayAlertAsync("Debug","Save button clicked!","OK");` from `EditPlaylistPage.OnSaveChangesClicked`. Validation, error and success messages are unchanged.
- Every `DisplayAlertAsync` title in `Pages/`, `Components/` and `Services/` was reviewed. The only other `"Debug"` alert (`"Chose Thumbnail"`) is inside a block that is already commented out, so it can never appear. I left it alone.
- `EditMediaPage` and `EditThumbnailPage` contain no debug alerts.

### 2.2 Sidebar and login state (item 2)

**Cause:** `AppShell` had one `ShellContent` ("Login"), and a successful login *pushed* `HomePage` onto that section's stack. The flyout therefore kept showing "Login" as the only item, which is leftover template navigation. Home also got a back arrow leading to the login form (see item 8).

**Fix (no new auth-state infrastructure):**

- `AppShell.xaml` now has two sections, `login` and `home`, plus a `Log out` `MenuItem`.
- `AppShell.OnNavigated` sets visibility from the current section:
  - Signed out (Login section): only Login is shown, and the flyout is disabled because there is nowhere to go.
  - Signed in (Home section): Home and Log out are shown, and the flyout is enabled.
  - The Home section is reached only through a successful login, so no separate auth flag is needed.
- `LoginPage` navigates to `//home` instead of pushing `HomePage`. It clears the password field before doing so. The unused `"HomePage"` route registration was removed so Home cannot be stacked twice.
- **Log out** (new; the app had no logout before) works as follows:
  1. Asks for confirmation.
  2. Calls the existing, previously unused `AuthService.SignOutAsync()`, which clears the stored tokens, and resets `UserSession`.
  3. Pops the Home stack to its root, which releases an active player through `PlaybackPage`'s existing unload handling.
  4. Navigates to `//login`.
- An expired session (`ErrorPresenter`) now goes through the same `AppShell.ShowLoginAsync()`. Without that, the Home section's stack, including a playing `PlaybackPage`, would survive behind the login page.

### 2.3 Auto-filled media titles (item 3)

- New pure helper `Utilities/MediaTitleSuggestion.cs`, which has unit tests.
  - `FromFileName` drops only the last extension (`Ep. 1 - Intro.v2.wav` becomes `Ep. 1 - Intro.v2`) and trims the result. It keeps names like `.mp3` intact and caps the title at 255 characters, the field's limit.
  - `Apply` fills the title when the field is empty, or when it still holds the previous auto-filled suggestion. A typed or edited title is never replaced.
- `UploadMediaPage` calls it after a file is picked. The title stays editable, and validation and the upload flow are unchanged. A successful upload resets the suggestion together with the form.

### 2.4 Missing playback thumbnails (item 4): root cause

**How each page gets artwork**
- The library, playlist and playback endpoints all return a fresh pre-signed `ThumbnailUrl` built from `MediaFile.Thumbnail`. That data path is the same everywhere and works correctly.
- The difference is on the client. `PlaybackPage.LoadPlaybackMediaCore` sets `MediaThumbnail.IsVisible = ContentType.StartsWith("audio/")`, which is meant to hide the image for video. The library pages have no such check.

**Why some media had no usable type**
- The client added the upload's file part as a bare `StreamContent` with **no `Content-Type` header**. I verified this by printing the multipart body.
- ASP.NET then reports `IFormFile.ContentType == ""`. I verified this with the real form parser.
- `MediaController.UploadMedia` stored that value as-is. Only `.mov` had a special case.
- Media uploaded before 2026-11-08 has `""` as well, because `ContentType` was not recorded at all back then.

**How this matches the observations**

| Observation | Explanation |
|---|---|
| Library thumbnails work | The library pages don't check `ContentType`. |
| Uploaded MP3s lose artwork during playback | Their stored type is `""`, which is not `audio/*`. |
| Switching to an affected song hides the artwork | `IsVisible` is recomputed for each track from that track's type. |
| The **MP3 version** of Messmer works | It's a converted file, and the processing worker stores `audio/mpeg`. |
| Reusing a working thumbnail doesn't help | Visibility depends on the media's type, not on the thumbnail. |
| Playlist thumbnails work | Playlists have no content type gate. |

I cannot see the production database, so I could not confirm the stored values row by row. The code paths fully explain every observation, though.

**Fix (at the source, not a display workaround)**

1. **Client:** `UploadMediaPage` now sets the file part's `Content-Type` from `FileResult.ContentType`.
2. **API:** the new `Infrastructure/MediaContentTypes.Resolve()` chooses the stored type:
   - the known extension decides first, using the same values the conversion and grafting pipeline writes (`.mp3` gives `audio/mpeg`, and so on);
   - otherwise the client's declared type is used;
   - otherwise `application/octet-stream`.

   This replaces the old `.mov` special case and also protects against any other client that sends no type.
3. **Existing data:** a new migration, `BackfillMediaContentTypes`, fills in the type for rows whose `ContentType` is empty or `application/octet-stream`. It uses the extension of `OriginalFileName`, or of `S3ObjectKey` as a fallback. It never overwrites a real type and is safe to run twice. `Down` is a deliberate no-op.

**Side effects of the fix (all are the originally intended behavior)**

Media that previously had an empty type will now:
- show its artwork during playback (if it's audio);
- be offered **conversion** in the media editor, which only enables Convert for `audio/*` and `video/*`;
- pass the grafting type filter;
- if it's video, be played through the Windows read-ahead stream, like `.mov` uploads already were. That stream was the earlier fix for video streaming; affected videos had been falling back to the plain URL path.

### 2.5 Picker initial selections (item 5)

- `ShowPlaylistSongs` sets `SortModePicker.SelectedIndex = (int)_currentSortMode`, which is Playlist Order.
- `PlaybackPage` sets `PlaybackModePicker.SelectedIndex = (int)_currentPlaybackMode`, which is Normal.
- Both values come from the page's existing default field, and the item order matches each enum's order, so the picker can't show something different from the real state.
- Neither selection was ever persisted (the app doesn't use `Preferences` for them), so no saved preference can be changed.
- Each change handler fires once at construction:
  - The sort handler sorts the still-empty list.
  - The playback handler returns early because the timeline is empty.

  So ordering and playback behavior are unchanged.

### 2.6 All Thumbnails page (item 6)

- **New page:** `Pages/ShowThumbnailsPage.xaml(.cs)`, route `ShowThumbnailsPage`, registered as transient.
- **Layout:** copies the All Playlists page: title and caption, then rows with `Filo.ListRow` and `Filo.ThumbFrame`, a placeholder icon, the name, and an Edit ghost button.
- **Search:** follows the existing browse pattern (an `InputShell` + `SearchBar`, case-insensitive `Contains` on the name). The search text is kept when you return from the editor, and the empty state switches to "No thumbnails match your search."
- **Data:** uses the existing `GET api/thumbnails` and reloads in `OnAppearing`, so renames and deletes appear on return.
- **Editing:** tapping the name or Edit opens the existing `EditThumbnailPage` with `ThumbnailId`. No editing, deletion or association logic was added.
- **Entry point:** an **All thumbnails** tile on Home, next to "Upload thumbnail" and "All playlists".

### 2.7 Feature descriptions (item 7)

Every text was checked against the code that implements the feature:

| Feature | Text | Based on |
|---|---|---|
| Normal | "Plays tracks in the playlist's current order, then starts again from the top." | `BuildNormalFuture`. The order is the sorted list passed from `ShowPlaylistSongs`, and the list is appended again at the end. |
| Shuffle All | "Plays every track once in a random order, then reshuffles." | `BuildShuffleAllFuture` (Fisher–Yates over the whole playlist, rebuilt at the end) |
| Random No Repeat | "Picks a random track each time, never the one that just played." | `BuildRandomNoRepeatFuture` excludes only the current track |
| True Random | "Picks any track at random each time, so a track can play twice in a row." | `BuildTrueRandomFuture` |
| Audio Normalization | "Evens out volume so tracks play at a similar loudness. Tracks that haven't been analyzed play at their original volume." | Per-track gain from the loudness analysis (target −16 LUFS, limited by true peak). Tracks without analysis get 0 dB. |
| Grafting (page subtitle) | "Join 2–20 audio files, or 2–20 video files, end to end into one new file. Your original files are kept." | The API enforces 2–20 files of one type, the grafter concatenates them, and the output is a new media record |
| Media Tools (Home) | "Grafting joins several audio or video files into one new file. To convert a file to another format, open it from a playlist and choose Edit." | Conversion lives in `EditMediaPage`, which already says "Create a converted copy… The original will be preserved." |

How the playback help appears:
- The mode caption sits under the mode picker and changes with the mode actually applied.
- The picker has a tooltip listing all four modes, using the existing `ToolTipProperties` pattern.
- The normalization caption sits under its switch.

### 2.8 Back navigation (item 8)

- No page customizes back navigation (no `BackButtonBehavior`, `OnBackButtonPressed` or custom `TitleView`), so every back arrow is the standard Shell one.
- **The one clear problem:** because Home was pushed onto the Login stack, the home screen showed a back arrow that returned to the login form while you were still signed in. Home is now a root section, so it has no back arrow.
- **Not changed:**
  - Sub-pages still show the standard Shell back arrow. On Windows, Shell puts it at the left of the navigation bar, beside the menu button.
  - The Register page keeps its back arrow to Login. That arrow is correct.
- **Ambiguous:** without the playtester's screenshot I can't tell whether the report meant the Home arrow or Shell's standard Windows placement. Ask them to re-check after this change.

---

## 3. API endpoints

- **No new or removed endpoints.**
- **Changed behavior:** `POST api/media/upload` now stores a content type resolved from the file extension (see 2.4) instead of the client's raw part header.

---

## 4. Files (this task)

**New**
- `Filo.Api/Infrastructure/MediaContentTypes.cs`
- `Filo.Api/Migrations/20261202020334_BackfillMediaContentTypes.cs` (+ `.Designer.cs`)
- `Filo.Api.Tests/MediaContentTypeTests.cs`
- `FiloMediaPlayer/Pages/ShowThumbnailsPage.xaml` (+ `.xaml.cs`)
- `FiloMediaPlayer/Utilities/MediaTitleSuggestion.cs`
- `FiloMediaPlayer.Tests/MediaTitleSuggestionTests.cs`
- `Filo_UI_Fixes_Report.md` (this report)

**Modified**
- `Filo.Api/Controllers/MediaController.cs`: upload content type
- `Filo.Api.Tests/TestHost.cs`: the fake S3 now supports `PutObjectAsync`
- `FiloMediaPlayer/AppShell.xaml`, `AppShell.xaml.cs`: Home section, Log out, sidebar state, `ShowLoginAsync`, All Thumbnails route
- `FiloMediaPlayer/MauiProgram.cs`: registers `ShowThumbnailsPage`
- `FiloMediaPlayer/Pages/LoginPage.xaml.cs`: navigates to `//home` and clears the password
- `FiloMediaPlayer/Services/ErrorPresenter.cs`: an expired session uses `ShowLoginAsync`
- `FiloMediaPlayer/Pages/EditPlaylistPage.xaml.cs`: debug alert removed
- `FiloMediaPlayer/Pages/UploadMediaPage.xaml.cs`: title auto-fill and part `Content-Type`
- `FiloMediaPlayer/Pages/PlaybackPage.xaml`, `.xaml.cs`: mode picker initialization, mode and normalization descriptions
- `FiloMediaPlayer/Pages/ShowPlaylistSongs.xaml.cs`: sort picker initialization
- `FiloMediaPlayer/Pages/HomePage.xaml`, `.xaml.cs`: All thumbnails tile, Media Tools caption
- `FiloMediaPlayer/Pages/MediaGraftingPage.xaml`: clearer subtitle
- `FiloMediaPlayer/Pages/EditThumbnailPage.xaml`: comment now names its entry point
- `FiloMediaPlayer.Tests/FiloMediaPlayer.Tests.csproj`: links `MediaTitleSuggestion.cs`

---

## 5. Build and automated test results

| Check | Result |
|---|---|
| `FiloMediaPlayer` build (`net10.0-windows10.0.26100.0`, x64, XAML compiled) | Succeeded, 0 errors. The 2 warnings are the existing `NU1903` advisory for `SQLitePCLRaw.lib.e_sqlite3` 2.1.10; there are no new compiler or XAML warnings. |
| `Filo.Api` build | Succeeded, 0 warnings |
| `FiloMediaPlayer.Tests` | **159 passed**, 0 failed (147 existing + 12 new title-suggestion tests) |
| `Filo.Api.Tests` | **54 passed**, 0 failed (38 existing + 16 new content-type tests) |
| Backfill migration on real PostgreSQL 18 | Passed. Run against a throwaway local cluster (scratchpad, own port, since deleted), not any shared database. See below. |

New API tests:
- an upload **with no part `Content-Type`**, exactly as the old client sent it, is stored as `audio/mpeg`, and the playback endpoint returns an `audio/*` type with a thumbnail URL;
- the resolver's precedence rules;
- agreement with the processing pipeline's types.

Migration check: I seeded rows covering an empty `.mp3`, an upper-case `.MP3` stored as `application/octet-stream`, a name with no extension (S3 key fallback), `.mp4`, an already-typed row, an unknown `.txt`, and a whitespace-only type with extra dots in the name.
- Every blank or generic row was repaired correctly.
- The real type and the unknown extension were left unchanged.
- A second run updated 0 rows.

---

## 6. Manual testing steps

These need the running app and a test account; I did not run them. Please use a **test account**, not production user data.

1. **Login and sidebar**
   - At startup the sidebar is disabled. Sign in: Home appears with no back arrow, and the sidebar lists only **Home** and **Log out**.
   - Log out and cancel: nothing happens. Log out and confirm: you return to the login page with the password field empty, and the sidebar is disabled.
   - Sign in again: you land on Home, not a previously open page.
   - Start playback, then log out: the audio stops.
2. **Editor saves:** edit a playlist name and save. There's no debug popup, the success message shows, and the change persists. Do the same with a media title.
3. **Upload title**
   - Pick `Messmer the Impaler.mp3`: the title becomes `Messmer the Impaler`.
   - Pick another file without touching the title: it follows the new file.
   - Type your own title, then pick another file: your title stays. Upload and check that the title is used.
4. **Playback thumbnails:** upload a new MP3 with this build, assign a thumbnail, and play it: the artwork shows.
   - After the migration is applied, an older affected MP3 shows its artwork.
   - Switching between tracks keeps artwork for every audio track. Video tracks still show video, not artwork.
5. **Pickers:** open a playlist; the sort picker reads **Playlist Order**. Start playback; the mode picker reads **Normal** with the matching caption. Change both and confirm the behavior is unchanged.
6. **All Thumbnails**
   - Home, then All thumbnails: your thumbnails show with image and name, and search filters them.
   - Rename one and return: the list shows the new name, and a search stays applied.
   - Delete one and return: it is gone, and media or playlists that used it show default artwork.
7. **Descriptions:** hover the mode picker to see the tooltip, change the mode to watch the caption update, and read the normalization caption.

---

## 7. Unresolved issues and limitations

- **Migration needed for existing media.** Until `BackfillMediaContentTypes` is applied, media uploaded before this build still has no artwork during playback. New uploads are fixed straight away by the API change, even if the client isn't updated.
- **Loudness analysis has no UI trigger.** It can only be started through `POST api/processing-jobs/loudness-analysis/{id}` (used in `Filo.Api.http`). Most tracks are therefore "not analyzed", and normalization leaves them unchanged. The new caption says this honestly. A trigger, for example after upload, would be a separate feature.
- **Normalization only works on Windows.** The gain is applied only inside `#if WINDOWS`; on other platforms the switch has no effect. The caption doesn't mention this, because Windows is the target platform.
- **Pre-existing edge case, not changed:** if the playback mode is changed before the playlist finishes loading, `OnPlaybackModeChanged` returns early without applying it. The picker then shows the new mode while the old mode stays active. The new caption follows the mode actually applied, so it reveals the mismatch.
- **Sort and mode choices are not persisted.** They reset each time the page opens, which is existing behavior. Persisting them would be a new feature.
- **The back-arrow report is ambiguous.** See 2.8.
- **Manual UI testing** (section 6) still needs to be done by a person.

---

## 8. Deployment and configuration

Nothing was deployed. When you release:

1. **Apply migrations** with the manual, idempotent script described in `deploy/DEPLOYMENT.md` §5.1. Take an RDS snapshot first, as that document recommends:
   - `AddPendingStorageDeletions` (from the earlier deletion task, if not already applied);
   - `BackfillMediaContentTypes` (this task). It is data-only, with no schema change, and only fills blank or generic content types.
2. **Redeploy the API** so uploads store resolved content types.
3. **Ship the updated client.**
4. No new configuration keys or IAM changes are needed for this task. The `s3:DeleteObject` policy change from the deletion task still applies.

---

## Appendix: files from the earlier deletion task (also uncommitted)

`Filo.Api/Controllers/PlaylistsController.cs`, `ThumbnailsController.cs`, the deletion parts of `MediaController.cs`, `Data/FiloDbContext.cs`, `Program.cs`, `Migrations/FiloDbContextModelSnapshot.cs`, `Migrations/20261202014253_AddPendingStorageDeletions*`, `Models/PendingStorageDeletion.cs`, `Infrastructure/StorageCleanupService.cs`, `Infrastructure/StorageCleanupWorker.cs`, `DTOs/UpdateThumbnailRequest.cs` (API and client), `Filo.Api.Tests/` (except `MediaContentTypeTests.cs`), `FiloMediaPlayer.slnx`, `deploy/iam-s3-policy.json`, `Services/DeletionPrompt.cs`, `Pages/EditThumbnailPage.*`, and the delete-button changes in `EditMediaPage.*` and `EditPlaylistPage.*`.

`MediaController.cs` and `EditPlaylistPage.xaml.cs` contain changes from both tasks.
