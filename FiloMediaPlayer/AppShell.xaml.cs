using Microsoft.Extensions.DependencyInjection;

namespace FiloMediaPlayer;

public partial class AppShell : Shell
{
    public AppShell()
    {
        InitializeComponent();
        Routing.RegisterRoute("CreatePlaylistPage", typeof(CreatePlaylistPage));
        Routing.RegisterRoute("ShowPlaylistsPage", typeof(ShowPlaylistsPage));
        Routing.RegisterRoute("UploadMediaPage", typeof(UploadMediaPage));
        Routing.RegisterRoute("ShowPlaylistSongs", typeof(ShowPlaylistSongs));
        Routing.RegisterRoute("UploadThumbnailPage", typeof(UploadThumbnailPage));
        Routing.RegisterRoute("EditPlaylistPage", typeof(EditPlaylistPage));
        Routing.RegisterRoute("PlaybackPage", typeof(PlaybackPage));
        Routing.RegisterRoute("ManagePlaylistMediaPage", typeof(ManagePlaylistMediaPage));
        Routing.RegisterRoute("EditMediaPage", typeof(EditMediaPage));
        Routing.RegisterRoute("ManageMediaPlaylistsPage",typeof(ManageMediaPlaylistsPage));
        Routing.RegisterRoute("RegisterPage",typeof(RegisterPage));
        Routing.RegisterRoute(nameof(MediaGraftingPage),typeof(MediaGraftingPage));
        Routing.RegisterRoute(nameof(ShowThumbnailsPage), typeof(ShowThumbnailsPage));
        Routing.RegisterRoute(nameof(EditThumbnailPage), typeof(EditThumbnailPage));

        // HomePage is no longer a pushed route: it is the "home" section
        // (see AppShell.xaml), so it has no back arrow to the login form.

        UpdateFlyoutForSection();
    }

    // Absolute routes of the two sections.
    public const string LoginRoute = "//login";
    public const string HomeRoute = "//home";

    private bool IsSignedInSection => CurrentItem?.CurrentItem?.CurrentItem == HomeItem;

    protected override void OnNavigated(ShellNavigatedEventArgs args)
    {
        base.OnNavigated(args);
        UpdateFlyoutForSection();
    }

    // Login appears only while signed out; Home and Log out only while
    // signed in. The Home section can only be reached by logging in.
    private void UpdateFlyoutForSection()
    {
        bool signedIn = IsSignedInSection;

        Shell.SetFlyoutItemIsVisible(LoginItem, !signedIn);
        Shell.SetFlyoutItemIsVisible(HomeItem, signedIn);
        Shell.SetFlyoutItemIsVisible(LogoutMenuItem, signedIn);

        // Signed out there is nothing to navigate to.
        FlyoutBehavior = signedIn ? FlyoutBehavior.Flyout : FlyoutBehavior.Disabled;
    }

    /// <summary>
    /// Closes every page opened after login (which also releases an active
    /// player), then shows the login page. Used for logout and for an
    /// expired session.
    /// </summary>
    public async Task ShowLoginAsync()
    {
        if (IsSignedInSection)
        {
            FlyoutIsPresented = false;

            // The Home section keeps its own page stack; clear it so the
            // next sign-in starts at Home instead of a stale page.
            await Navigation.PopToRootAsync(false);
        }

        await GoToAsync(LoginRoute);
    }

    private async void OnLogoutClicked(object sender, EventArgs e)
    {
        bool confirmed = await DisplayAlertAsync(
            "Log out?",
            "You will need to sign in again to use your library.",
            "Log out",
            "Cancel");

        if (!confirmed)
            return;

        try
        {
            var services = Handler?.MauiContext?.Services;

            if (services?.GetService<AuthService>() is AuthService authService)
                await authService.SignOutAsync();

            if (services?.GetService<UserSession>() is UserSession session)
            {
                session.UserId = 0;
                session.Username = "";
                session.Email = "";
            }
        }
        catch (Exception ex)
        {
            // Clearing local tokens should not fail; never block logout on it.
            System.Diagnostics.Debug.WriteLine($"Logout cleanup failed: {ex}");
        }

        await ShowLoginAsync();
    }
}
