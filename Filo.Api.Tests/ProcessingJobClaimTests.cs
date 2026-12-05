using Filo.Api.Controllers;
using Filo.Api.Data;
using Filo.Api.DTOs;
using Filo.Api.Models;
using Filo.Api.Models.Processing;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Npgsql;

namespace Filo.Api.Tests;

/// <summary>
/// Runs only when FILO_TEST_POSTGRES holds a connection string for a
/// disposable PostgreSQL server (e.g. "Host=127.0.0.1;Port=55432;
/// Username=postgres"). The job claim relies on PostgreSQL row locking
/// (FOR UPDATE SKIP LOCKED), which SQLite cannot reproduce.
/// </summary>
public sealed class PostgresFactAttribute : FactAttribute
{
    public const string Variable = "FILO_TEST_POSTGRES";

    public PostgresFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(Variable)))
            Skip = $"Set {Variable} to a disposable PostgreSQL server to run this test.";
    }
}

public sealed class ProcessingJobClaimTests : IDisposable
{
    private const string WorkerKey = "test-worker-key";
    private const int OwnerId = 1;

    private readonly string? _connectionString;

    private readonly IConfiguration _configuration = new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ProcessingWorker:ApiKey"] = WorkerKey,
            ["ProcessingWorker:StaleJobMinutes"] = "5",
            ["ProcessingWorker:MaxAttempts"] = "3",
            ["S3:BucketName"] = "test-bucket"
        })
        .Build();

    public ProcessingJobClaimTests()
    {
        var server = Environment.GetEnvironmentVariable(PostgresFactAttribute.Variable);
        if (string.IsNullOrWhiteSpace(server))
            return;

        // A fresh, uniquely named database per test; dropped in Dispose.
        var builder = new NpgsqlConnectionStringBuilder(server)
        {
            Database = $"filo_claim_test_{Guid.NewGuid():N}"
        };
        _connectionString = builder.ConnectionString;

        using var context = NewContext();
        context.Database.EnsureCreated();
        context.Users.Add(new ApplicationUser { Id = OwnerId, UserName = "owner" });
        context.SaveChanges();
    }

    private FiloDbContext NewContext() =>
        new(new DbContextOptionsBuilder<FiloDbContext>().UseNpgsql(_connectionString).Options);

    private ProcessingJobsController Controller(FiloDbContext context)
    {
        var http = new DefaultHttpContext();
        http.Request.Headers["X-Worker-Key"] = WorkerKey;

        return new ProcessingJobsController(context, _configuration, new FakeS3().Client)
        {
            ControllerContext = new ControllerContext { HttpContext = http }
        };
    }

    private async Task<int?> ClaimAsync(string workerId)
    {
        using var context = NewContext();
        var result = await Controller(context).ClaimJob(new ClaimProcessingJobRequest { WorkerId = workerId });

        if (result is NoContentResult)
            return null;

        var ok = Assert.IsType<OkObjectResult>(result);
        return (int)ok.Value!.GetType().GetProperty("ProcessingJobId")!.GetValue(ok.Value)!;
    }

    private int AddJob(
        ProcessingJobStatus status,
        DateTime? createdAt = null,
        DateTime? lastHeartbeatAt = null,
        int attempts = 0,
        string? workerId = null)
    {
        using var context = NewContext();
        var job = new ProcessingJob
        {
            OwnerUserId = OwnerId,
            JobType = "LoudnessAnalysis",
            Status = status,
            CreatedAt = createdAt ?? DateTime.UtcNow,
            StartedAt = status == ProcessingJobStatus.Processing ? lastHeartbeatAt : null,
            LastHeartbeatAt = lastHeartbeatAt,
            AttemptCount = attempts,
            WorkerId = workerId
        };
        context.ProcessingJobs.Add(job);
        context.SaveChanges();
        return job.ProcessingJobId;
    }

    private ProcessingJob Load(int id)
    {
        using var context = NewContext();
        return context.ProcessingJobs.AsNoTracking().Single(j => j.ProcessingJobId == id);
    }

    // ---- concurrency ----

    [PostgresFact]
    public async Task ConcurrentWorkers_NeverClaimTheSameJob()
    {
        const int jobCount = 40;
        var start = DateTime.UtcNow.AddMinutes(-10);
        var ids = Enumerable.Range(0, jobCount)
            .Select(i => AddJob(ProcessingJobStatus.Queued, createdAt: start.AddSeconds(i)))
            .ToList();

        // Eight claimers hammer the queue at once, each with its own
        // connection, until it is empty.
        var claims = new System.Collections.Concurrent.ConcurrentBag<(string Worker, int Job)>();
        var gate = new TaskCompletionSource();

        var claimers = Enumerable.Range(1, 8).Select(n => Task.Run(async () =>
        {
            await gate.Task;
            var worker = $"worker-{n}";
            while (await ClaimAsync(worker) is int job)
                claims.Add((worker, job));
        })).ToList();

        gate.SetResult();
        await Task.WhenAll(claimers);

        var claimed = claims.Select(c => c.Job).ToList();
        Assert.Equal(jobCount, claimed.Count);
        Assert.Equal(ids.OrderBy(i => i), claimed.Distinct().OrderBy(i => i));
        Assert.True(claims.Select(c => c.Worker).Distinct().Count() > 1, "only one claimer got work");

        foreach (var (worker, job) in claims)
        {
            var row = Load(job);
            Assert.Equal(ProcessingJobStatus.Processing, row.Status);
            Assert.Equal(worker, row.WorkerId);
            Assert.Equal(1, row.AttemptCount);
        }
    }

    [PostgresFact]
    public async Task Claim_TakesTheOldestQueuedJobFirst()
    {
        var newer = AddJob(ProcessingJobStatus.Queued, createdAt: DateTime.UtcNow.AddMinutes(-1));
        var older = AddJob(ProcessingJobStatus.Queued, createdAt: DateTime.UtcNow.AddMinutes(-2));

        Assert.Equal(older, await ClaimAsync("w"));
        Assert.Equal(newer, await ClaimAsync("w"));
        Assert.Null(await ClaimAsync("w"));
    }

    // ---- abandoned-job recovery ----

    [PostgresFact]
    public async Task ActiveJob_IsNotReclaimed()
    {
        var job = AddJob(ProcessingJobStatus.Processing, lastHeartbeatAt: DateTime.UtcNow, attempts: 1, workerId: "alive");

        Assert.Null(await ClaimAsync("other"));
        Assert.Equal("alive", Load(job).WorkerId);
    }

    [PostgresFact]
    public async Task AbandonedJob_IsReclaimed_AndTheOldWorkerCanNoLongerFinishIt()
    {
        var job = AddJob(ProcessingJobStatus.Processing,
            lastHeartbeatAt: DateTime.UtcNow.AddMinutes(-10), attempts: 1, workerId: "crashed");

        Assert.Equal(job, await ClaimAsync("rescuer"));

        var row = Load(job);
        Assert.Equal(ProcessingJobStatus.Processing, row.Status);
        Assert.Equal("rescuer", row.WorkerId);
        Assert.Equal(2, row.AttemptCount);

        // If the "crashed" worker was only stalled, its late calls are refused.
        using var context = NewContext();
        var controller = Controller(context);
        Assert.IsType<ConflictResult>(await controller.Heartbeat(job, new HeartbeatRequest { WorkerId = "crashed" }));
        Assert.IsType<ConflictObjectResult>(await controller.CompleteJob(job, new CompleteProcessingJobRequest { WorkerId = "crashed" }));
        Assert.IsType<NoContentResult>(await controller.Heartbeat(job, new HeartbeatRequest { WorkerId = "rescuer" }));
    }

    [PostgresFact]
    public async Task JobAbandonedTooOften_IsFailed_AndTheQueueContinues()
    {
        var exhausted = AddJob(ProcessingJobStatus.Processing,
            createdAt: DateTime.UtcNow.AddHours(-1),
            lastHeartbeatAt: DateTime.UtcNow.AddMinutes(-10), attempts: 3, workerId: "w3");
        var queued = AddJob(ProcessingJobStatus.Queued);

        Assert.Equal(queued, await ClaimAsync("w"));

        var failed = Load(exhausted);
        Assert.Equal(ProcessingJobStatus.Failed, failed.Status);
        Assert.Contains("stopped responding 3 time(s)", failed.ErrorMessage);
        Assert.NotNull(failed.CompletedAt);
    }

    [PostgresFact]
    public async Task FinishedJobs_AreNeverReclaimed()
    {
        var old = DateTime.UtcNow.AddHours(-1);
        AddJob(ProcessingJobStatus.Completed, lastHeartbeatAt: old, attempts: 1);
        AddJob(ProcessingJobStatus.Failed, lastHeartbeatAt: old, attempts: 1);
        AddJob(ProcessingJobStatus.Canceled, lastHeartbeatAt: old);

        Assert.Null(await ClaimAsync("w"));
    }

    [PostgresFact]
    public async Task Claim_RejectsAWrongWorkerKey()
    {
        AddJob(ProcessingJobStatus.Queued);
        using var context = NewContext();
        var controller = Controller(context);
        controller.HttpContext.Request.Headers["X-Worker-Key"] = "wrong";

        Assert.IsType<UnauthorizedResult>(
            await controller.ClaimJob(new ClaimProcessingJobRequest { WorkerId = "w" }));
    }

    public void Dispose()
    {
        if (_connectionString == null)
            return;

        NpgsqlConnection.ClearAllPools();
        using var context = NewContext();
        context.Database.EnsureDeleted();
    }
}
