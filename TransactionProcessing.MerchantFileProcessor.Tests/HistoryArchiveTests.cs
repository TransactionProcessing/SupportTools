using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using TransactionProcessing.MerchantFileProcessor.Configuration;
using TransactionProcessing.MerchantFileProcessor.Persistence;
using TransactionProcessing.MerchantFileProcessor.Services;
using Xunit;

namespace TransactionProcessing.MerchantFileProcessor.Tests;

public sealed class HistoryArchiveTests : IDisposable
{
    private const string PendingMerchant = "pending";
    private const string CompletedMerchant = "done";
    private const string RetryMerchant = "retry";
    private const string ContractId = "contract";

    private readonly string directory = Path.Combine(Path.GetTempPath(), "merchant-history-test-" + Guid.NewGuid());
    private readonly Factory factory;
    private readonly HistoryArchiveStore store;
    private readonly DateTimeOffset now = new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);

    public HistoryArchiveTests()
    {
        Directory.CreateDirectory(directory);
        var options = new DbContextOptionsBuilder<MerchantFileProcessorDbContext>()
            .UseSqlite($"Data Source={Path.Combine(directory, "live.sqlite")};Pooling=False").Options;
        factory = new Factory(options);
        using var db = factory.CreateDbContext();
        db.Database.EnsureCreated();
        store = new HistoryArchiveStore(factory, new HistoryRetentionOptions { ArchiveDirectory = directory, BatchSize = 1 });
    }

    [Fact]
    public async Task Archives_at_boundary_preserves_pending_and_replay_and_expires_at_fourteen_days()
    {
        await using (var db = factory.CreateDbContext())
        {
            var scheduled = now.AddDays(-8);
            db.MerchantRunRecords.AddRange(Run(CompletedMerchant, scheduled), Run(PendingMerchant, scheduled),
                Run("today", now.Date), Run(RetryMerchant, now.AddDays(-8), MerchantRunStatuses.Failed));
            var completed = File(CompletedMerchant, scheduled, now.AddDays(-7), true);
            completed.LineStatuses.Add(new() { LineNumber = 1, ProcessingStatus = "Successful", LineData = "line", UpdatedUtc = now });
            db.FileSendRecords.AddRange(completed, File(PendingMerchant, scheduled, now.AddDays(-20), false),
                File(RetryMerchant, scheduled, now.AddDays(-8), true),
                File("young", scheduled, now.AddDays(-7).AddTicks(1), false));
            db.MerchantProcessingConfigurationRecords.Add(new() { Id = 1, ConfigurationJson = "unchanged", UpdatedUtc = now });
            await db.SaveChangesAsync();
        }

        var result = await store.RunAsync(now, default);
        Assert.Equal(1, result.Files);
        Assert.Equal(1, result.Lines);
        Assert.Equal(1, result.Runs);
        var rows = await store.SearchAsync(CompletedMerchant, null, null, null, 0, now, default);
        Assert.Equal(2, rows.Count);
        var file = Assert.Single(rows, r => r.Kind == "File");
        Assert.Equal("line", Assert.Single(await store.GetLinesAsync(file.Id, 0, now, default)).Data);
        await using (var db = factory.CreateDbContext())
        {
            Assert.Equal(3, await db.FileSendRecords.CountAsync());
            Assert.Equal(3, await db.MerchantRunRecords.CountAsync());
            Assert.Equal("unchanged", (await db.MerchantProcessingConfigurationRecords.SingleAsync()).ConfigurationJson);
        }
        var status = new FileStatusStore(factory);
        var merchant = new MerchantOptions { MerchantId = RetryMerchant };
        var contract = new ContractOptions { ContractId = ContractId };
        Assert.True(await status.HasSuccessfulUploadAsync(merchant, contract, scheduledRunUtc: now.AddDays(-8), default));
        Assert.Contains(await status.GetPendingStatusPollTargetsAsync(default), f => f.MerchantId == PendingMerchant);
        var expired = await store.RunAsync(now.AddDays(7), default);
        Assert.Equal(1, expired.DeletedFiles);
        Assert.Equal(1, expired.DeletedLines);
        Assert.Empty(await store.SearchAsync(CompletedMerchant, null, null, null, 0, now.AddDays(7), default));
        Assert.Contains(await status.GetPendingStatusPollTargetsAsync(default), f => f.MerchantId == PendingMerchant);
    }

    [Fact]
    public async Task Interrupted_after_archive_commit_is_safe_to_retry()
    {
        await using (var db = factory.CreateDbContext())
        {
            var scheduled = now.AddDays(-8);
            db.MerchantRunRecords.Add(Run(CompletedMerchant, scheduled));
            var file = File(CompletedMerchant, scheduled, scheduled, true);
            file.LineStatuses.Add(new() { LineNumber = 1, ProcessingStatus = "Successful", UpdatedUtc = now });
            db.FileSendRecords.Add(file);
            await db.SaveChangesAsync();
            await db.Database.ExecuteSqlRawAsync("CREATE TRIGGER fail_delete BEFORE DELETE ON FileSendRecords BEGIN SELECT RAISE(ABORT, 'interrupted'); END;");
        }
        await Assert.ThrowsAsync<SqliteException>(() => store.RunAsync(now, default));
        await using (var db = factory.CreateDbContext())
        {
            Assert.Equal(1, await db.FileSendRecords.CountAsync());
            Assert.Equal(1, await db.FileSendRecordLineStatuses.CountAsync());
            await db.Database.ExecuteSqlRawAsync("DROP TRIGGER fail_delete");
        }
        await store.RunAsync(now, default);
        await store.RunAsync(now, default);
        var rows = await store.SearchAsync(CompletedMerchant, null, null, null, 0, now, default);
        Assert.Equal(2, rows.Count);
        Assert.Single(await store.GetLinesAsync(Assert.Single(rows, r => r.Kind == "File").Id, 0, now, default));
    }

    [Fact]
    public async Task Incremental_vacuum_keeps_database_writable_and_filters_archive()
    {
        await using (var db = factory.CreateDbContext())
        {
            await db.Database.OpenConnectionAsync();
            await db.Database.ExecuteSqlRawAsync("PRAGMA auto_vacuum = INCREMENTAL");
            await db.Database.ExecuteSqlRawAsync("VACUUM");
            var scheduled = now.AddDays(-8);
            db.MerchantRunRecords.Add(Run(CompletedMerchant, scheduled));
            var file = File(CompletedMerchant, scheduled, scheduled, true);
            file.FileContent = new string('x', 100_000);
            db.FileSendRecords.Add(file);
            await db.SaveChangesAsync();
        }
        long pagesBefore;
        await using (var db = factory.CreateDbContext())
        {
            await db.Database.OpenConnectionAsync();
            using var pageCommand = db.Database.GetDbConnection().CreateCommand();
            pageCommand.CommandText = "PRAGMA page_count";
            pagesBefore = Convert.ToInt64(await pageCommand.ExecuteScalarAsync());
        }
        await store.RunAsync(now, default);
        Assert.Empty(await store.SearchAsync("other", null, null, null, 0, now, default));
        Assert.Empty(await store.SearchAsync(null, "missing", null, null, 0, now, default));
        Assert.Empty(await store.SearchAsync(null, null, DateOnly.FromDateTime(now.Date), null, 0, now, default));
        Assert.Single(await store.SearchAsync(CompletedMerchant, "done.txt", null, null, 0, now, default));
        await using var live = factory.CreateDbContext();
        await live.Database.OpenConnectionAsync();
        using var command = live.Database.GetDbConnection().CreateCommand();
        command.CommandText = "PRAGMA auto_vacuum";
        Assert.Equal(2L, await command.ExecuteScalarAsync());
        command.CommandText = "PRAGMA page_count";
        Assert.True(Convert.ToInt64(await command.ExecuteScalarAsync()) < pagesBefore);
        live.MerchantRunRecords.Add(Run("new", now));
        await live.SaveChangesAsync();
    }

    [Fact]
    public async Task Archive_failure_leaves_live_history_intact()
    {
        await using (var db = factory.CreateDbContext())
        {
            var scheduled = now.AddDays(-8);
            db.MerchantRunRecords.Add(Run(CompletedMerchant, scheduled));
            db.FileSendRecords.Add(File(CompletedMerchant, scheduled, scheduled, true));
            await db.SaveChangesAsync();
        }
        var badStore = new HistoryArchiveStore(factory, new HistoryRetentionOptions { ArchiveDirectory = Path.Combine(directory, "live.sqlite") });
        await Assert.ThrowsAnyAsync<IOException>(() => badStore.RunAsync(now, default));
        await using var live = factory.CreateDbContext();
        Assert.Equal(1, await live.FileSendRecords.CountAsync());
        Assert.Equal(1, await live.MerchantRunRecords.CountAsync());
    }

    [Fact]
    public void Error_summaries_are_bounded_and_exclude_stack_traces()
    {
        var message = HistoryErrorSummary.FromException(new Exception(new string('x', 5000)));
        Assert.Equal(2048, message!.Length);
        Assert.DoesNotContain(" at ", message);
    }

    private static MerchantRunRecord Run(string merchant, DateTimeOffset scheduled, string status = "Succeeded") =>
        new() { MerchantId = merchant, ScheduledRunUtc = scheduled, CompletedUtc = scheduled, Status = status };

    private static FileSendRecord File(string merchant, DateTimeOffset scheduled, DateTimeOffset processed, bool complete) =>
        new() { MerchantId = merchant, ContractId = ContractId, ScheduledRunUtc = scheduled, ProcessedUtc = processed,
            Status = "Succeeded", ProcessingCompleted = complete, EstateId = Guid.NewGuid().ToString(),
            FileProcessorFileId = Guid.NewGuid().ToString(), FileName = merchant + ".txt" };

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(directory, recursive: true);
    }

    private sealed class Factory(DbContextOptions<MerchantFileProcessorDbContext> options)
        : IDbContextFactory<MerchantFileProcessorDbContext>
    {
        public MerchantFileProcessorDbContext CreateDbContext() => new(options);
    }
}
