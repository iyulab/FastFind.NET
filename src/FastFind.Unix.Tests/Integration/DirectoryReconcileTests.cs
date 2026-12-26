using AwesomeAssertions;
using FastFind.Interfaces;
using FastFind.Models;

namespace FastFind.Unix.Tests.Integration;

/// <summary>
/// After a directory is moved in any way the file system allows, the index holds what is on the disk: nothing at the old
/// paths, everything at the new ones. The watcher reports a directory once, whatever it holds.
/// </summary>
[Trait("Category", "Functional")]
public sealed class DirectoryReconcileTests : IDisposable
{
    private readonly string _base;
    private readonly string _root;
    private readonly string _outside;

    public DirectoryReconcileTests()
    {
        // The real path: macOS reports events under /private/var for a temp folder named /var.
        var temp = Path.GetTempPath();
        if (OperatingSystem.IsMacOS() && temp.StartsWith("/var/", StringComparison.Ordinal)) temp = "/private" + temp;
        _base = Path.Combine(temp, "fastfind-reconcile-" + Guid.NewGuid().ToString("N"));
        _root = Path.Combine(_base, "root");
        _outside = Path.Combine(_base, "outside");
        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(_outside);
    }

    public void Dispose()
    {
        try { Directory.Delete(_base, recursive: true); } catch (IOException) { }
    }

    private static void Fill(string directory, int files = 3)
    {
        foreach (var sub in new[] { "", "a", "a/b", "a/b/c", "d" })
        {
            var target = Path.Combine(directory, sub);
            Directory.CreateDirectory(target);
            for (var i = 0; i < files; i++) File.WriteAllText(Path.Combine(target, $"w{i}.txt"), "x");
        }
    }

    private async Task<ISearchEngine> StartAsync(Action<IndexingOptions>? configure = null)
    {
        var engine = OperatingSystem.IsMacOS() ? UnixSearchEngine.CreateMacOSSearchEngine() : UnixSearchEngine.CreateLinuxSearchEngine();
        var options = new IndexingOptions
        {
            SpecificDirectories = { _root },
            EnableMonitoring = true,
            ExcludedPaths = new List<string>(),
            ExcludedExtensions = new List<string>(),
        };
        configure?.Invoke(options);
        await engine.StartIndexingAsync(options);

        // The watch is live once it has reported something.
        var probe = Path.Combine(_root, "probe.live");
        await WaitUntilAsync(async () =>
        {
            File.WriteAllText(probe, DateTime.UtcNow.Ticks.ToString());
            return (await IndexedAsync(engine)).Contains(probe);
        });
        File.Delete(probe);
        await WaitUntilAsync(async () => !(await IndexedAsync(engine)).Contains(probe));
        return engine;
    }

    private async Task<HashSet<string>> IndexedAsync(ISearchEngine engine)
    {
        var result = await engine.SearchAsync(new SearchQuery { SearchText = "", BasePath = _root, IncludeDirectories = true, IncludeFiles = true, MaxResults = null });
        var paths = new HashSet<string>(StringComparer.Ordinal);
        await foreach (var item in result.Files)
            if (item.FullPath != _root) paths.Add(item.FullPath);
        return paths;
    }

    private HashSet<string> OnDisk() => Directory.EnumerateFileSystemEntries(_root, "*", SearchOption.AllDirectories).ToHashSet(StringComparer.Ordinal);

    private async Task ShouldEqualDiskAsync(ISearchEngine engine)
    {
        var disk = OnDisk();
        await WaitUntilAsync(async () => (await IndexedAsync(engine)).SetEquals(disk));
        (await IndexedAsync(engine)).Should().BeEquivalentTo(disk);
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(12);
        while (!await condition() && DateTime.UtcNow < deadline) await Task.Delay(100);
    }

    [PosixFact]
    public async Task A_Folder_Moved_Into_A_New_Folder_Of_Its_Own_Old_Name_Is_Followed()
    {
        var wrap = Path.Combine(_root, "wrap");
        Fill(wrap);
        using var engine = await StartAsync();

        Directory.Move(wrap, wrap + ".aside");
        Directory.CreateDirectory(wrap);
        Directory.Move(wrap + ".aside", Path.Combine(wrap, "inner"));

        await ShouldEqualDiskAsync(engine);
    }

    [PosixFact]
    public async Task Wrapping_And_Unwrapping_Again_And_Again_Loses_Nothing()
    {
        var wrap = Path.Combine(_root, "wrap");
        Fill(wrap);
        using var engine = await StartAsync();

        for (var i = 0; i < 40; i++)
        {
            Directory.Move(wrap, wrap + ".aside");
            Directory.CreateDirectory(wrap);
            Directory.Move(wrap + ".aside", Path.Combine(wrap, "inner"));
            Directory.Move(Path.Combine(wrap, "inner"), wrap + ".aside");
            Directory.Delete(wrap);
            Directory.Move(wrap + ".aside", wrap);
        }

        await ShouldEqualDiskAsync(engine);
    }

    [PosixFact]
    public async Task A_Folder_Moved_Into_Another_Folder_Is_Followed()
    {
        Fill(Path.Combine(_root, "A"));
        using var engine = await StartAsync();

        Directory.CreateDirectory(Path.Combine(_root, "Box"));
        Directory.Move(Path.Combine(_root, "A"), Path.Combine(_root, "Box", "A"));

        await ShouldEqualDiskAsync(engine);
    }

    [PosixFact]
    public async Task A_Folder_Moved_In_From_Outside_The_Locations_Brings_Its_Contents_And_Takes_Them_Out_Again()
    {
        var there = Path.Combine(_outside, "in");
        Fill(there);
        using var engine = await StartAsync();

        Directory.Move(there, Path.Combine(_root, "in"));
        await ShouldEqualDiskAsync(engine);

        Directory.Move(Path.Combine(_root, "in"), there);
        await ShouldEqualDiskAsync(engine);
    }

    [PosixFact]
    public async Task What_A_Moved_Folder_Brings_Meets_The_Rules_Of_The_Pass()
    {
        var there = Path.Combine(_outside, "in");
        Fill(there);
        File.WriteAllText(Path.Combine(there, "a", "skip.tmp"), "x");
        Directory.CreateDirectory(Path.Combine(there, ".git", "objects"));
        File.WriteAllText(Path.Combine(there, ".git", "objects", "plain"), "x");
        using var engine = await StartAsync(o =>
        {
            o.ExcludedExtensions = new List<string> { ".tmp" };
            o.MaxDepth = 2; // root 0 · in 1 · in/a 2: a's own entries are listed, a/b is not entered
        });

        Directory.Move(there, Path.Combine(_root, "in"));

        var into = Path.Combine(_root, "in");
        await WaitUntilAsync(async () => (await IndexedAsync(engine)).Contains(Path.Combine(into, "a", "w0.txt")));
        var indexed = await IndexedAsync(engine);
        indexed.Should().Contain(Path.Combine(into, "a", "w0.txt")).And.Contain(Path.Combine(into, "a", "b"));
        indexed.Should().NotContain(p => p.EndsWith(".tmp") || p.Contains("/.git") || p.Contains("/a/b/"));
    }

    [PosixFact]
    public async Task A_Full_Index_Takes_No_More_Than_It_May_Hold()
    {
        var there = Path.Combine(_outside, "in");
        Fill(there);
        File.WriteAllText(Path.Combine(_root, "one.txt"), "x");
        using var engine = await StartAsync(o => o.MaxFileCount = 6);

        Directory.Move(there, Path.Combine(_root, "in"));

        await WaitUntilAsync(async () => (await IndexedAsync(engine)).Count >= 6);
        await Task.Delay(500);
        (await IndexedAsync(engine)).Count.Should().Be(6);
    }
}
