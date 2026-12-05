namespace FiloMediaPlayer.DTOs
{
    // The name is the only editable property of a thumbnail.
    public class UpdateThumbnailRequest
    {
        public string Name { get; set; } = string.Empty;
    }
}
