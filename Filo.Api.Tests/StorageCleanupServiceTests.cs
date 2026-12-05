using Amazon.S3;
using Filo.Api.Infrastructure;
using Microsoft.EntityFrameworkCore;
using static Filo.Api.Tests.TestHost;

namespace Filo.Api.Tests;

public class StorageCleanupServiceTests : IDisposable
{
    private readonly TestHost _host = new();

    public void Dispose() => _host.Dispose();

    [Theory]
    [InlineData("users/1/media/a.mp3", 1, true)]
    [InlineData("processed/1/5/output.mp3", 1, true)]
    [InlineData("users/2/media/a.mp3", 1, false)]
    [InlineData("users/10/media/a.mp3", 1, false)]
    [InlineData("users/1/../2/media/a.mp3", 1, false)]
    [InlineData("other/1/a.mp3", 1, false)]
    [InlineData("", 1, false)]
    public void IsOwnedKey_OnlyAllowsTheOwnersPrefixes(string key, int userId, bool expected)
    {
        Assert.Equal(expected, StorageCleanupService.IsOwnedKey(key, userId));
    }

    [Fact]
    public async Task KeyOutsideOwnersPrefix_IsNeverDeleted()
    {
        using (var context = _host.NewContext())
        {
            var cleanup = _host.Cleanup(context);
            var pending = cleanup.Enqueue($"users/{Bob}/media/x.mp3", Alice, "Media");
            await context.SaveChangesAsync();

            Assert.True(await cleanup.TryDeleteAsync(new[] { pending }));
        }

        Assert.Empty(_host.S3.DeletedKeys);
        using var check = _host.NewContext();
        Assert.Empty(await check.PendingStorageDeletions.ToListAsync());
    }

    [Fact]
    public async Task KeyStillUsedByAnotherRecord_IsKept()
    {
        var shared = _host.AddMedia(Alice, "Still here");

        using (var context = _host.NewContext())
        {
            var cleanup = _host.Cleanup(context);
            var pending = cleanup.Enqueue(shared.S3ObjectKey, Alice, "Media");
            await context.SaveChangesAsync();

            await cleanup.TryDeleteAsync(new[] { pending });
        }

        Assert.Empty(_host.S3.DeletedKeys);
    }

    [Fact]
    public async Task ProcessDue_SkipsRowsAttemptedRecently()
    {
        _host.S3.DeleteFailure = new AmazonS3Exception("down");

        using (var context = _host.NewContext())
        {
            var cleanup = _host.Cleanup(context);
            var pending = cleanup.Enqueue($"users/{Alice}/media/x.mp3", Alice, "Media");
            await context.SaveChangesAsync();
            await cleanup.TryDeleteAsync(new[] { pending });
        }

        _host.S3.DeleteFailure = null;

        using (var context = _host.NewContext())
        {
            // Just attempted, so not due for another 10 minutes.
            Assert.Equal(0, await _host.Cleanup(context).ProcessDueAsync(100, TimeSpan.FromMinutes(10)));
        }

        Assert.Empty(_host.S3.DeletedKeys);
    }
}
