using System.Runtime.CompilerServices;
using System.Threading.Channels;
using AwesomeAssertions;
using FastFind.Indexing;
using FastFind.Interfaces;
using FastFind.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
#if WINDOWS_PACKAGE
using FastFind.Windows.Implementation;
#endif

namespace FastFind.LostChangesTesting;

/// <summary>
/// Changes a monitor lost are found in the directories they were made in. Compiled into both platforms' test projects, over
/// each one's engine and provider and a real disk.
/// </summary>
[Trait("Category", "Functional")]
public sealed class LostChangesTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "fastfind-lost-" + Guid.NewGuid().ToString("N"));

    public LostChangesTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
        foreach (var file in Directory.GetFiles(Path.GetDirectoryName(_root)!, Path.GetFileName(_root) + ".db*"))
            try { File.Delete(file); } catch (IOException) { }
    }

    private string At(params string[] parts) => Path.Combine([_root, .. parts]);

    private void Write(string text, params string[] parts)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(At(parts))!);
        File.WriteAllText(At(parts), text);
    }

#if WINDOWS_PACKAGE
    private static ISearchIndex NewIndex() => new WindowsSearchIndex(NullLogger<WindowsSearchIndex>.Instance);

    private static ISearchEngine EngineOver(IFileSystemProvider provider, ISearchIndex index) =>
        new WindowsSearchEngineImpl(provider, index,
            new FastFind.Windows.WindowsSearchEngineOptions(), NullLogger<WindowsSearchEngineImpl>.Instance);

    private static IFileSystemProvider Disk() => new WindowsFileSystemProvider(NullLogger<WindowsFileSystemProvider>.Instance);
#else
    private static ISearchIndex NewIndex() => new FastFind.Unix.MemorySearchIndex();

    private static ISearchEngine EngineOver(IFileSystemProvider provider, ISearchIndex index) =>
        new FastFind.Unix.UnixSearchEngineImpl(provider, searchIndex: index);

    private static IFileSystemProvider Disk() => OperatingSystem.IsMacOS()
        ? new FastFind.Unix.MacOS.MacOSFileSystemProvider()
        : new FastFind.Unix.Linux.LinuxFileSystemProvider();
#endif

    private IndexingOptions Options() => new()
    {
        SpecificDirectories = { _root },
        EnableMonitoring = true,
        ExcludedPaths = new List<string> { At("excluded") },
        ExcludedExtensions = new List<string> { ".tmp" },
    };

    private static async Task PassAsync(ISearchEngine engine, IndexingOptions options)
    {
        await engine.StartIndexingAsync(options);
        await UntilAsync(() => Task.FromResult(!engine.IsIndexing));
    }

    private static async Task UntilAsync(Func<Task<bool>> condition, int seconds = 20)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (!await condition() && DateTime.UtcNow < deadline) await Task.Delay(50);
    }

    private async Task<Dictionary<string, long>> IndexedAsync(ISearchEngine engine)
    {
        var result = await engine.SearchAsync(new SearchQuery { SearchText = "", BasePath = _root, IncludeDirectories = true, IncludeFiles = true, MaxResults = null });
        var found = new Dictionary<string, long>();
        await foreach (var item in result.Files)
        {
            var name = Path.GetRelativePath(_root, item.FullPath).Replace('\\', '/');
            if (name != ".") found[name] = item.IsDirectory ? -1 : item.Size;
        }
        return found;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_Index_Equals_The_Disk_After_Changes_Were_Lost(bool stored)
    {
        await using var store = stored ? FastFind.SQLite.SqlitePersistence.Create(_root + ".db") : null;
        if (store is not null) await store.InitializeAsync();
        var index = store is null ? NewIndex() : new PersistentSearchIndex(store);

        Write("x", "kept", "a.txt");
        Write("x", "kept", "gone.txt");
        Write("x", "old", "deep", "f.txt");
        Write("x", "removed", "f.txt");
        Write("x", "kept", "same.txt");
        Write("x", "taken", "inner", "was.txt");
        Write("x", "taker", "inner", "is.txt");
        Write("x", "swap");
        Write("x", "untouched", "deep", "f.txt");

        // Long before the loss, and each a time of its own.
        var hours = 1.0;
        foreach (var directory in Directory.GetDirectories(_root, "*", SearchOption.AllDirectories).OrderByDescending(d => d.Length).Append(_root))
            Directory.SetLastWriteTimeUtc(directory, DateTime.UtcNow.AddHours(-(hours += 0.1)));

        var provider = new Silent(Disk());
        using var engine = EngineOver(provider, index);
        await PassAsync(engine, Options());
        var raised = new List<string>();
        engine.FileChanged += (_, e) => { lock (raised) raised.Add($"{e.ChangeType} {Path.GetRelativePath(_root, e.NewPath).Replace('\\', '/')}"); };
        var since = DateTime.UtcNow.AddSeconds(-1);

        Write("longer now", "kept", "a.txt");       // seen because its directory is read for the next two
        Write("x", "kept", "b.txt");
        File.Delete(At("kept", "gone.txt"));
        Directory.Move(At("old"), At("new"));
        Directory.Delete(At("removed"), recursive: true);
        Directory.Delete(At("taken"), recursive: true);
        Directory.Move(At("taker"), At("taken"));
        File.Delete(At("swap"));
        Write("x", "swap", "inside.txt");
        Write("x", "made", "deeper", "f.txt");
        Write("x", "excluded", "f.txt");
        Write("x", "kept", "scratch.tmp");
        provider.Say(new LostChanges(_root, since));

        var expected = new Dictionary<string, long>
        {
            ["kept"] = -1, ["kept/a.txt"] = 10, ["kept/b.txt"] = 1, ["kept/same.txt"] = 1,
            ["taken"] = -1, ["taken/inner"] = -1, ["taken/inner/is.txt"] = 1,
            ["new"] = -1, ["new/deep"] = -1, ["new/deep/f.txt"] = 1,
            ["swap"] = -1, ["swap/inside.txt"] = 1,
            ["made"] = -1, ["made/deeper"] = -1, ["made/deeper/f.txt"] = 1,
            ["untouched"] = -1, ["untouched/deep"] = -1, ["untouched/deep/f.txt"] = 1,
        };
        await UntilAsync(async () => (await IndexedAsync(engine)).Count == expected.Count && (await IndexedAsync(engine)).All(e => expected.TryGetValue(e.Key, out var size) && size == e.Value));
        (await IndexedAsync(engine)).Should().BeEquivalentTo(expected);

        lock (raised)
        {
            raised.Should().Contain(["Created kept/b.txt", "Deleted kept/gone.txt", "Modified kept/a.txt", "Created new", "Deleted old", "Deleted removed"]);
            raised.Should().NotContain(r => r.EndsWith(" ."), "a loss names no change");
            raised.Should().NotContain(r => r.Contains("untouched") || r.Contains("same.txt") || r.Contains("excluded") || r.Contains(".tmp"));
        }
    }

    [Fact]
    public async Task Only_Directories_Written_Since_The_Loss_Began_Are_Compared()
    {
        Write("x", "a", "f.txt");
        Write("x", "b", "f.txt");
        var index = NewIndex();
        using var engine = EngineOver(new Silent(Disk()), index);
        await PassAsync(engine, Options());

        var since = DateTime.UtcNow;
        var compared = new List<string>();
        var sweep = new LostChangeSweep(index, (d, _) => { compared.Add(d.NewPath); return Task.CompletedTask; }, () => false,
            NullLogger.Instance, TimeSpan.Zero, path => path == At("b") ? since : since.AddTicks(-1));
        await sweep.SweepAsync(_root, since, CancellationToken.None);

        compared.Should().Equal(At("b"));
    }

    [Fact]
    public async Task Losses_Said_While_A_Pass_Runs_Are_One_Sweep_After_It()
    {
        using var index = NewIndex();
        var running = true;
        var compared = 0;
        var sweep = new LostChangeSweep(index, (_, _) => { Interlocked.Increment(ref compared); return Task.CompletedTask; }, () => Volatile.Read(ref running),
            NullLogger.Instance, TimeSpan.FromMilliseconds(20), _ => DateTime.UtcNow);

        for (var i = 0; i < 5; i++) sweep.Report(new LostChanges(_root, DateTime.UtcNow.AddMinutes(-1)), CancellationToken.None);
        await Task.Delay(300);
        Volatile.Read(ref compared).Should().Be(0);

        Volatile.Write(ref running, false);
        await UntilAsync(() => Task.FromResult(Volatile.Read(ref compared) > 0));
        await Task.Delay(300);
        Volatile.Read(ref compared).Should().Be(1);
    }

    [Fact]
    public void A_Loss_Begins_Before_The_Last_Change_That_Arrived()
    {
        var loss = new ChangeLoss();
        loss.Take().Should().BeEmpty();

        var before = DateTime.UtcNow;
        loss.Seen(_root);
        loss.Lost(_root);
        loss.Dropped(DateTime.Now.AddMinutes(-5));

        var lost = loss.Take().Should().ContainSingle().Subject;
        lost.NewPath.Should().Be(_root);
        lost.SinceUtc.Should().BeCloseTo(before.AddMinutes(-5) - ChangeLoss.Margin, TimeSpan.FromSeconds(5), "the earliest of what was lost counts");
        loss.Take().Should().BeEmpty();
    }

#if !WINDOWS_PACKAGE
    [Fact]
    public async Task Changes_Dropped_Because_Nobody_Took_Them_Are_Said_To_Be_Lost()
    {
        using var disk = Disk();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var changes = disk.MonitorChangesAsync([_root], new MonitoringOptions(), stop.Token).GetAsyncEnumerator(stop.Token);

        // The watch is live once it has reported something; then nobody takes what it reports.
        var first = changes.MoveNextAsync().AsTask();
        for (var i = 0; !first.IsCompleted; i++)
        {
            File.WriteAllText(At($"probe-{i}"), "x");
            await Task.WhenAny(first, Task.Delay(100, stop.Token));
        }

        var reported = 0;
        LostChanges? lost = null;
        for (var burst = 0; burst < 5 && lost is null; burst++)
        {
            Parallel.For(0, FastFind.Unix.Common.UnixFileSystemProvider.MaxPendingChanges + 1000, i => File.WriteAllText(At($"b{burst}-{i}"), ""));
            await Task.Delay(1000, stop.Token); // the watcher's thread queues them
            while (lost is null && reported++ < 20 * (burst + 1) && await changes.MoveNextAsync()) lost = changes.Current as LostChanges;
        }

        lost.Should().NotBeNull();
        lost!.NewPath.Should().Be(_root);
        lost.SinceUtc.Should().BeBefore(DateTime.UtcNow);
    }
#endif

    /// <summary>The real disk under a monitor that reports only what the test says.</summary>
    private sealed class Silent(IFileSystemProvider disk) : IFileSystemProvider
    {
        private readonly Channel<FileChangeEventArgs> _said = Channel.CreateUnbounded<FileChangeEventArgs>();

        public void Say(FileChangeEventArgs change) => _said.Writer.TryWrite(change);

        public PlatformType SupportedPlatform => disk.SupportedPlatform;
        public bool IsAvailable => true;
        public IAsyncEnumerable<FileItem> EnumerateFilesAsync(IEnumerable<string> locations, IndexingOptions options, CancellationToken cancellationToken = default) =>
            disk.EnumerateFilesAsync(locations, options, cancellationToken);
        public Task<FileItem?> GetFileInfoAsync(string filePath, CancellationToken cancellationToken = default) => disk.GetFileInfoAsync(filePath, cancellationToken);
        public Task<IEnumerable<FastFind.Interfaces.DriveInfo>> GetAvailableLocationsAsync(CancellationToken cancellationToken = default) => disk.GetAvailableLocationsAsync(cancellationToken);
        public async IAsyncEnumerable<FileChangeEventArgs> MonitorChangesAsync(
            IEnumerable<string> locations, MonitoringOptions options, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await foreach (var change in _said.Reader.ReadAllAsync(cancellationToken)) yield return change;
        }
        public Task<bool> ExistsAsync(string path, CancellationToken cancellationToken = default) => disk.ExistsAsync(path, cancellationToken);
        public Task<string> GetFileSystemTypeAsync(string path, CancellationToken cancellationToken = default) => disk.GetFileSystemTypeAsync(path, cancellationToken);
        public ProviderPerformance GetPerformanceInfo() => disk.GetPerformanceInfo();
        public void Dispose() => disk.Dispose();
    }
}
