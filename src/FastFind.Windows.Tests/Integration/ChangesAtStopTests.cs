using System.Collections.Concurrent;
using System.Diagnostics;
using FastFind.Interfaces;
using FastFind.Models;
using FastFind.SQLite;
using FastFind.Windows.Implementation;
using FastFind.Windows.Tests.Helpers;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace FastFind.Windows.Tests.Integration;

/// <summary>
/// Changes the monitor reported and the engine has not applied when it is disposed: an index that outlives the
/// engine gets them, and what it does not get is said once.
/// </summary>
/// <remarks>
/// The token that ends the engine was cancelled while the queue was full, so every queued change was dropped with a
/// warning of its own, and the index kept deleted files.
/// </remarks>
[Trait("Category", "Functional")]
public sealed class ChangesAtStopTests : IAsyncLifetime
{
    private const int Files = 40;
    private const string Held = @"C:\scripted\held.txt";

    private readonly string _path = Path.Combine(Path.GetTempPath(), $"fastfind-stop-{Guid.NewGuid():N}.db");
    private SqlitePersistence _store = null!;

    public async Task InitializeAsync()
    {
        _store = SqlitePersistence.Create(_path);
        await _store.InitializeAsync();
    }

    public async Task DisposeAsync()
    {
        await _store.DisposeAsync();
        foreach (var suffix in new[] { "", "-wal", "-shm" })
        {
            try { File.Delete(_path + suffix); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task A_Store_Should_Get_The_Queued_Changes_Before_The_Engine_Is_Gone()
    {
        var log = new WarningLog();
        var (engine, provider) = await EngineWithAQueueAsync(new SearchEngineOptions { Persistence = _store }.ResolveIndex()!, log);

        var dispose = Task.Run(engine.Dispose);
        await Task.Delay(200);
        provider.ReleaseInfo();
        await dispose.WaitAsync(TimeSpan.FromSeconds(15));

        _store.Count.Should().Be(1, "the deletions were queued before the engine was disposed; only the held file is left");
        log.Warnings.Should().BeEmpty();
    }

    [Fact]
    public async Task What_A_Store_Does_Not_Get_Should_Be_Said_Once()
    {
        var log = new WarningLog();
        var (engine, _) = await EngineWithAQueueAsync(new SearchEngineOptions { Persistence = _store }.ResolveIndex()!, log);

        await Task.Run(engine.Dispose).WaitAsync(TimeSpan.FromSeconds(15)); // the held change is never answered

        log.Warnings.Should().ContainSingle().Which.Should().StartWith($"{Files + 1} reported changes were not applied");
    }

    [Fact]
    public async Task An_Index_In_Memory_Should_Not_Hold_The_Engine_Back()
    {
        var log = new WarningLog();
        var (engine, _) = await EngineWithAQueueAsync(new WindowsSearchIndex(NullLogger<WindowsSearchIndex>.Instance), log);

        var clock = Stopwatch.StartNew();
        await Task.Run(engine.Dispose).WaitAsync(TimeSpan.FromSeconds(15));

        clock.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(1.5), "the index goes with the engine, so there is nothing to wait for");
        log.Warnings.Should().BeEmpty("no index is left to disagree with the file system");
    }

    /// <summary>An engine that applies a change it cannot finish, with the deletion of every other file queued behind it.</summary>
    private static async Task<(WindowsSearchEngineImpl Engine, ScriptedFileSystemProvider Provider)> EngineWithAQueueAsync(
        ISearchIndex index, WarningLog log)
    {
        var provider = new ScriptedFileSystemProvider { HeldPath = Held };
        var paths = Enumerable.Range(0, Files).Select(i => $@"C:\scripted\f{i}.txt").ToList();
        foreach (var path in paths.Append(Held))
        {
            var item = ScriptedFileSystemProvider.File(path);
            provider.Items.Add(item);
            provider.OnDisk[path] = item;
        }

        var engine = new WindowsSearchEngineImpl(provider, index, new WindowsSearchEngineOptions(), log);
        await engine.StartIndexingAsync(new IndexingOptions
        {
            SpecificDirectories = { @"C:\scripted" },
            EnableMonitoring = true,
            ExcludedPaths = new List<string>(),
            ExcludedExtensions = new List<string>(),
        });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (engine.IsIndexing) await Task.Delay(10, timeout.Token);
        index.Count.Should().Be(Files + 1);

        provider.Report(new FileChangeEventArgs(FileChangeType.Modified, Held));
        foreach (var path in paths) provider.Report(new FileChangeEventArgs(FileChangeType.Deleted, path));
        while (!provider.InfoRequests.Contains(Held)) await Task.Delay(10, timeout.Token);
        await Task.Delay(300); // the monitor hands the rest to the engine's queue
        log.Warnings.Clear();
        return (engine, provider);
    }

    private sealed class WarningLog : ILogger<WindowsSearchEngineImpl>
    {
        public ConcurrentBag<string> Warnings { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Warning) Warnings.Add(formatter(state, exception));
        }
    }
}
