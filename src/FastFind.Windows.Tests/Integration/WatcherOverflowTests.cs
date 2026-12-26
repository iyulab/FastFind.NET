using System.Collections.Concurrent;
using AwesomeAssertions;
using FastFind.Interfaces;
using FastFind.Models;
using FastFind.Windows.Mft;
using Microsoft.Extensions.Logging;
using Xunit;

namespace FastFind.Windows.Tests.Integration;

/// <summary>A real watcher whose buffer a burst overflows: the index ends equal to the disk all the same.</summary>
[Trait("Category", "Functional")]
public sealed class WatcherOverflowTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "fastfind-overflow-" + Guid.NewGuid().ToString("N"));

    public WatcherOverflowTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public async Task The_Index_Equals_The_Disk_After_The_Watchers_Buffer_Overflowed()
    {
        for (var d = 0; d < 20; d++)
        {
            Directory.CreateDirectory(At(d));
            for (var i = 0; i < 20; i++) File.WriteAllText(Path.Combine(At(d), $"before-{i}.txt"), "x");
        }

        using var log = new Overflows();
        using var engine = WindowsSearchEngine.CreateWindowsSearchEngine(o => o.FileWatcherBufferSize = 4096, log, ProviderMode.Standard);
        await engine.StartIndexingAsync(new IndexingOptions
        {
            SpecificDirectories = { _root },
            EnableMonitoring = true,
            ExcludedPaths = new List<string>(),
            ExcludedExtensions = new List<string>(),
        });
        await UntilAsync(() => Task.FromResult(!engine.IsIndexing), 15);
        await UntilAsync(async () =>
        {
            File.WriteAllText(Path.Combine(_root, "probe.live"), DateTime.UtcNow.Ticks.ToString());
            return (await IndexedAsync(engine)).Contains(Path.Combine(_root, "probe.live"));
        }, 15);

        for (var burst = 0; burst < 20 && log.Count == 0; burst++)
        {
            await Parallel.ForAsync(0, 20, (d, _) =>
            {
                for (var i = 0; i < 100; i++) File.WriteAllText(Path.Combine(At(d), $"burst-{burst}-{i}-{new string('n', 120)}.txt"), "x");
                File.Delete(Path.Combine(At(d), $"before-{burst}.txt"));
                return ValueTask.CompletedTask;
            });
        }

        log.Count.Should().BeGreaterThan(0, "without an overflow this checks nothing");
        var disk = Directory.EnumerateFileSystemEntries(_root, "*", SearchOption.AllDirectories).ToHashSet(StringComparer.OrdinalIgnoreCase);
        await UntilAsync(async () => (await IndexedAsync(engine)).SetEquals(disk), 30);

        var indexed = await IndexedAsync(engine);
        disk.Except(indexed, StringComparer.OrdinalIgnoreCase).Should().BeEmpty("every file on the disk is found");
        indexed.Except(disk, StringComparer.OrdinalIgnoreCase).Should().BeEmpty("nothing that is gone is found");
    }

    private string At(int directory) => Path.Combine(_root, $"d{directory}");

    private async Task<HashSet<string>> IndexedAsync(ISearchEngine engine)
    {
        var result = await engine.SearchAsync(new SearchQuery { SearchText = "", BasePath = _root, IncludeDirectories = true, IncludeFiles = true, MaxResults = null });
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await foreach (var item in result.Files)
            if (!string.Equals(item.FullPath, _root, StringComparison.OrdinalIgnoreCase)) paths.Add(item.FullPath);
        return paths;
    }

    private static async Task UntilAsync(Func<Task<bool>> condition, int seconds)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (!await condition() && DateTime.UtcNow < deadline) await Task.Delay(100);
    }

    /// <summary>Counts what the provider says of its watcher.</summary>
    private sealed class Overflows : ILoggerFactory, ILogger
    {
        private readonly ConcurrentQueue<Exception> _seen = new();
        public int Count => _seen.Count;
        public ILogger CreateLogger(string categoryName) => this;
        public void AddProvider(ILoggerProvider provider) { }
        public void Dispose() { }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (exception is InternalBufferOverflowException) _seen.Enqueue(exception);
        }
    }
}
