using AwesomeAssertions;
using FastFind.Interfaces;
using FastFind.Models;
using FastFind.Windows;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace FastFind.Windows.Tests.Integration;

/// <summary>Folders moved on a real disk under a real watcher: the index ends equal to the disk.</summary>
[Trait("Category", "Functional")]
public sealed class MovedFolderMonitoringTests : IDisposable
{
    private readonly string _base = Path.Combine(Path.GetTempPath(), "fastfind-moved-" + Guid.NewGuid().ToString("N"));
    private readonly string _root;

    public MovedFolderMonitoringTests()
    {
        _root = Path.Combine(_base, "root");
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_base, recursive: true); } catch (IOException) { }
    }

    private static void Fill(string directory)
    {
        Directory.CreateDirectory(Path.Combine(directory, "inner"));
        File.WriteAllText(Path.Combine(directory, "top.txt"), "x");
        File.WriteAllText(Path.Combine(directory, "inner", "f.txt"), "x");
    }

    private async Task<HashSet<string>> IndexedAsync(ISearchEngine engine)
    {
        var result = await engine.SearchAsync(new SearchQuery { SearchText = "", BasePath = _root, IncludeDirectories = true, IncludeFiles = true, MaxResults = null });
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await foreach (var item in result.Files)
            if (!string.Equals(item.FullPath, _root, StringComparison.OrdinalIgnoreCase)) paths.Add(item.FullPath);
        return paths;
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(12);
        while (!await condition() && DateTime.UtcNow < deadline) await Task.Delay(100);
    }

    [Theory]
    [InlineData("into-another")]
    [InlineData("into-its-old-name")]
    [InlineData("from-outside")]
    [InlineData("away-and-back")]
    public async Task The_Index_Equals_The_Disk_After_A_Folder_Is_Moved(string move)
    {
        var a = Path.Combine(_root, "A");
        var box = Path.Combine(_root, "Box");
        var outside = Path.Combine(_base, "outside");
        Fill(a);
        Fill(outside);

        using var engine = WindowsSearchEngine.CreateWindowsSearchEngine(NullLoggerFactory.Instance);
        await engine.StartIndexingAsync(new IndexingOptions
        {
            SpecificDirectories = { _root },
            EnableMonitoring = true,
            ExcludedPaths = new List<string>(),
            ExcludedExtensions = new List<string>(),
        });
        await WaitUntilAsync(() => Task.FromResult(!engine.IsIndexing));

        // The watch is live once it has reported something.
        var probe = Path.Combine(_root, "probe.live");
        await WaitUntilAsync(async () =>
        {
            File.WriteAllText(probe, DateTime.UtcNow.Ticks.ToString());
            return (await IndexedAsync(engine)).Contains(probe);
        });
        (await IndexedAsync(engine)).Should().Contain(probe, "the watch must be live before the move");

        switch (move)
        {
            case "into-another":
                Directory.CreateDirectory(box);
                Directory.Move(a, Path.Combine(box, "A"));
                break;
            case "into-its-old-name":
                Directory.CreateDirectory(box);
                Directory.Move(a, Path.Combine(box, "A"));
                Directory.Move(box, a);
                break;
            case "from-outside":
                Directory.Move(outside, Path.Combine(_root, "in"));
                break;
            case "away-and-back":
                Directory.Move(a, Path.Combine(_base, "away"));
                Directory.Move(Path.Combine(_base, "away"), box);
                break;
        }

        var disk = Directory.EnumerateFileSystemEntries(_root, "*", SearchOption.AllDirectories).ToHashSet(StringComparer.OrdinalIgnoreCase);
        await WaitUntilAsync(async () => (await IndexedAsync(engine)).SetEquals(disk));
        (await IndexedAsync(engine)).Should().BeEquivalentTo(disk);
    }
}
