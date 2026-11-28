using System.Diagnostics;

namespace FiloMediaPlayer.Diagnostics;

public readonly record struct DiagnosticDownloadResult(
    string Path,
    long Bytes,
    TimeSpan Elapsed,
    TimeSpan TimeToFirstByte)
{
    public double Mbps => Elapsed > TimeSpan.Zero ? Bytes * 8 / Elapsed.TotalSeconds / 1e6 : 0;
}

// Downloads a complete media file to a private temporary folder for the
// Debug-only local-cache playback experiment.
//
// - Uses the HttpClient it is given, which must not carry the API's bearer
//   token (the presigned URL is the only credential S3 needs).
// - Never logs the URL.
// - Writes to "<name>.partial" and renames on success; any failure or
//   cancellation deletes the partial file.
// - Refuses files above a size cap or when the disk is nearly full.
public sealed class DiagnosticMediaCache
{
    public const long DefaultMaxBytes = 4L * 1024 * 1024 * 1024;
    private const long FreeSpaceMargin = 512L * 1024 * 1024;

    private static readonly string[] MediaExtensions =
    {
        ".mp4", ".m4v", ".mov", ".webm", ".mkv", ".mp3", ".m4a", ".wav", ".flac"
    };

    private readonly HttpClient _client;
    private readonly string _root;
    private readonly long _maxBytes;
    private readonly Action<string> _log;
    private readonly Func<string, long?> _freeSpace;

    public DiagnosticMediaCache(
        HttpClient client,
        string root,
        Action<string> log,
        long maxBytes = DefaultMaxBytes,
        Func<string, long?>? freeSpaceProvider = null)
    {
        _client = client;
        _root = root;
        _log = log;
        _maxBytes = maxBytes;
        _freeSpace = freeSpaceProvider ?? GetFreeSpace;
    }

    public static string DefaultRoot =>
        Path.Combine(Path.GetTempPath(), "FiloDiagnosticCache");

    // Deletes leftovers from earlier runs (files still open are skipped).
    public int PurgeStaleFiles()
    {
        if (!Directory.Exists(_root))
            return 0;

        int deleted = 0;

        foreach (var file in Directory.EnumerateFiles(_root))
        {
            if (TryDelete(file))
                deleted++;
        }

        return deleted;
    }

    public async Task<DiagnosticDownloadResult> DownloadAsync(
        Uri uri,
        string? contentType,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(_root);

        string finalPath = Path.Combine(_root, $"{Guid.NewGuid():N}{ChooseExtension(uri, contentType)}");
        string partialPath = finalPath + ".partial";
        var stopwatch = Stopwatch.StartNew();

        try
        {
            using var response = await _client
                .GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);

            var timeToFirstByte = stopwatch.Elapsed;

            if (!response.IsSuccessStatusCode)
                throw new IOException($"Diagnostic download failed with HTTP {(int)response.StatusCode}.");

            long? expected = response.Content.Headers.ContentLength;

            if (expected > _maxBytes)
            {
                throw new IOException(
                    $"File is {expected / 1048576.0:F0} MiB; the diagnostic cache limit is " +
                    $"{_maxBytes / 1048576.0:F0} MiB.");
            }

            if (expected is long size &&
                _freeSpace(_root) is long free &&
                free < size + FreeSpaceMargin)
            {
                throw new IOException("Not enough free disk space for the diagnostic copy.");
            }

            _log($"diagnostic download started: {(expected is long e ? $"{e / 1048576.0:F1} MiB" : "unknown size")}, " +
                 $"first byte after {timeToFirstByte.TotalMilliseconds:F0} ms");

            long total = 0;

            await using (var body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
            await using (var file = new FileStream(
                partialPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                1 << 20,
                FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                var buffer = new byte[1 << 20];
                int lastDecile = -1;
                int read;

                while ((read = await body.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    total += read;

                    if (total > _maxBytes)
                        throw new IOException("Diagnostic download exceeded the size limit.");

                    await file.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);

                    if (expected is long length && length > 0)
                    {
                        int decile = (int)(total * 10 / length);

                        if (decile != lastDecile)
                        {
                            lastDecile = decile;
                            _log($"diagnostic download {decile * 10}% " +
                                 $"({total * 8 / Math.Max(0.001, stopwatch.Elapsed.TotalSeconds) / 1e6:F1} Mbps so far)");
                        }
                    }
                }
            }

            if (expected is long full && total != full)
                throw new IOException($"Diagnostic download ended early ({total}/{full} bytes).");

            File.Move(partialPath, finalPath);

            var result = new DiagnosticDownloadResult(finalPath, total, stopwatch.Elapsed, timeToFirstByte);

            _log($"diagnostic download complete: {total / 1048576.0:F1} MiB in " +
                 $"{result.Elapsed.TotalSeconds:F1}s = {result.Mbps:F1} Mbps (in-app, single connection)");

            return result;
        }
        catch
        {
            TryDelete(partialPath);
            TryDelete(finalPath);
            throw;
        }
    }

    internal static string ChooseExtension(Uri uri, string? contentType)
    {
        // Media Foundation picks a file source by extension, so keep the
        // original one (the S3 key keeps the upload's extension).
        string fromPath = Path.GetExtension(uri.AbsolutePath).ToLowerInvariant();

        if (MediaExtensions.Contains(fromPath))
            return fromPath;

        return contentType?.ToLowerInvariant() switch
        {
            "video/mp4" => ".mp4",
            "video/quicktime" => ".mov",
            "video/webm" => ".webm",
            "video/x-matroska" => ".mkv",
            "audio/mpeg" => ".mp3",
            "audio/mp4" => ".m4a",
            "audio/wav" or "audio/x-wav" => ".wav",
            "audio/flac" => ".flac",
            _ => ".mp4"
        };
    }

    public static bool TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);

            return true;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static long? GetFreeSpace(string path)
    {
        try
        {
            string? root = Path.GetPathRoot(Path.GetFullPath(path));
            return root is null ? null : new DriveInfo(root).AvailableFreeSpace;
        }
        catch
        {
            return null;
        }
    }
}
