using FiloMediaPlayer.Utilities;

namespace FiloMediaPlayer.Tests;

// Upload page: the title is filled in from the selected file's name.
public class MediaTitleSuggestionTests
{
    [Theory]
    [InlineData("Messmer the Impaler.mp3", "Messmer the Impaler")]
    [InlineData("Ep. 1 - Intro.v2.wav", "Ep. 1 - Intro.v2")]
    [InlineData("  spaced name .flac ", "spaced name")]
    [InlineData("no-extension", "no-extension")]
    [InlineData(".mp3", ".mp3")]
    [InlineData("", "")]
    [InlineData(null, "")]
    public void FromFileName_DropsOnlyTheExtension(string? fileName, string expected)
    {
        Assert.Equal(expected, MediaTitleSuggestion.FromFileName(fileName));
    }

    [Fact]
    public void FromFileName_IsCappedToTheFieldLength()
    {
        var title = MediaTitleSuggestion.FromFileName(new string('a', 300) + ".mp3");
        Assert.Equal(MediaTitleSuggestion.MaxLength, title.Length);
    }

    [Fact]
    public void Apply_EmptyField_UsesTheFileName()
    {
        Assert.Equal("Messmer the Impaler",
            MediaTitleSuggestion.Apply("", null, "Messmer the Impaler.mp3"));
    }

    [Fact]
    public void Apply_UntouchedSuggestion_FollowsANewlySelectedFile()
    {
        Assert.Equal("Second",
            MediaTitleSuggestion.Apply("First", "First", "Second.mp3"));
    }

    [Theory]
    [InlineData("My own title", null)]
    [InlineData("First (live)", "First")]   // the suggestion was edited
    public void Apply_UserTitle_IsNeverOverwritten(string current, string? lastSuggestion)
    {
        Assert.Equal(current,
            MediaTitleSuggestion.Apply(current, lastSuggestion, "Second.mp3"));
    }
}
