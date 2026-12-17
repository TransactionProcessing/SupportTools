using System.Text.Json;
using CentralLogging.Forwarder;
using Microsoft.Extensions.Logging;
using Shouldly;

namespace CentralLogging.Tests;

public sealed class ForwarderCheckpointStoreTests
{
    private const String FileIdentity = "file-one";
    private const String SourcePath = "source";
    private const String CheckpointFileName = "checkpoint.json";

    [Fact]
    public async Task Failed_persistence_does_not_advance_the_in_memory_checkpoint()
    {
        using TemporaryDirectory directory = new();
        String checkpointPath = Path.Combine(directory.Path, CheckpointFileName);
        Directory.CreateDirectory(checkpointPath);
        ForwarderCheckpointStore store = new();
        Exception? failure = await Record.ExceptionAsync(() => store.SaveOffsetAsync(SourcePath, FileIdentity, 143, checkpointPath, CancellationToken.None));
        (failure is IOException or UnauthorizedAccessException).ShouldBeTrue();
        (await store.GetOffsetAsync(SourcePath, FileIdentity, checkpointPath, CancellationToken.None)).ShouldBe(0);
        Directory.Delete(checkpointPath);
        await store.SaveOffsetAsync(SourcePath, FileIdentity, 143, checkpointPath, CancellationToken.None);
        (await store.GetOffsetAsync(SourcePath, FileIdentity, checkpointPath, CancellationToken.None)).ShouldBe(143);
    }

    [Fact]
    public async Task Offset_follows_file_identity_when_rotation_renames_the_file()
    {
        using TemporaryDirectory directory = new();
        String checkpointPath = Path.Combine(directory.Path, CheckpointFileName);
        CheckpointLogger logger = new();
        ForwarderCheckpointStore store = new(logger);

        await store.SaveOffsetAsync("C:/logs/current.json", FileIdentity, 143, checkpointPath, CancellationToken.None);
        Int64 offset = await store.GetOffsetAsync("C:/logs/current.json.1", FileIdentity, checkpointPath, CancellationToken.None);

        offset.ShouldBe(143);
        logger.Messages.ShouldContain(message => message.Contains("Reusing rotated checkpoint", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Saving_renamed_file_removes_its_old_path()
    {
        using TemporaryDirectory directory = new();
        String checkpointPath = Path.Combine(directory.Path, CheckpointFileName);
        ForwarderCheckpointStore store = new();

        await store.SaveOffsetAsync("C:/logs/current.json", FileIdentity, 143, checkpointPath, CancellationToken.None);
        await store.SaveOffsetAsync("C:/logs/current.json.1", FileIdentity, 143, checkpointPath, CancellationToken.None);

        using JsonDocument document = JsonDocument.Parse(await File.ReadAllTextAsync(checkpointPath));
        document.RootElement.TryGetProperty("C:/logs/current.json", out _).ShouldBeFalse();
        document.RootElement.TryGetProperty("C:/logs/current.json.1", out _).ShouldBeTrue();
    }

    [Fact]
    public async Task Reusing_a_path_for_a_different_file_does_not_reuse_its_offset()
    {
        using TemporaryDirectory directory = new();
        String checkpointPath = Path.Combine(directory.Path, CheckpointFileName);
        ForwarderCheckpointStore store = new();

        await store.SaveOffsetAsync("C:/logs/current.json", FileIdentity, 143, checkpointPath, CancellationToken.None);
        Int64 offset = await store.GetOffsetAsync("C:/logs/current.json", "replacement-file", checkpointPath, CancellationToken.None);

        offset.ShouldBe(0);
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public String Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), Guid.NewGuid().ToString("N"));

        public TemporaryDirectory() => Directory.CreateDirectory(this.Path);

        public void Dispose() => Directory.Delete(this.Path, recursive: true);
    }

    private sealed class CheckpointLogger : ILogger<ForwarderCheckpointStore>
    {
        public List<String> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull
        {
            _ = state;
            return null;
        }
        public Boolean IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                                Func<TState, Exception?, String> formatter)
        {
            if (this.IsEnabled(logLevel))
                this.Messages.Add($"{logLevel} {eventId.Id}: {formatter(state, exception)}");
        }
    }
}
