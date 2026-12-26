using AwesomeAssertions;
using FastFind.Models;
using FastFind.Windows.Implementation;
using FastFind.Windows.Tests.Helpers;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace FastFind.Windows.Tests.Integration;

/// <summary>
/// A directory the monitor reports without saying what is in it is read again, so the index holds what is on the disk.
/// </summary>
[Trait("Category", "Functional")]
public class DirectoryReconcileTests
{
    private const string Root = @"C:\scripted";

    private static (WindowsSearchEngineImpl Engine, WindowsSearchIndex Index) EngineOver(ScriptedFileSystemProvider provider)
    {
        var index = new WindowsSearchIndex(NullLogger<WindowsSearchIndex>.Instance);
        return (new WindowsSearchEngineImpl(provider, index, new WindowsSearchEngineOptions(), NullLogger<WindowsSearchEngineImpl>.Instance), index);
    }

    private static IndexingOptions Options() => new()
    {
        SpecificDirectories = { Root },
        EnableMonitoring = true,
        ExcludedPaths = new List<string>(),
        ExcludedExtensions = new List<string>(),
    };

    private static void Put(ScriptedFileSystemProvider provider, string path, bool directory = false, bool pass = false)
    {
        var item = ScriptedFileSystemProvider.File(path, directory ? FileAttributes.Directory : FileAttributes.Archive);
        provider.OnDisk[path] = item;
        if (pass) provider.Items.Add(item);
    }

    /// <summary>A folder `at` holding inner\f.txt.</summary>
    private static void Tree(ScriptedFileSystemProvider provider, string at, bool pass = false)
    {
        Put(provider, at, directory: true, pass);
        Put(provider, at + @"\inner", directory: true, pass);
        Put(provider, at + @"\inner\f.txt", pass: pass);
    }

    private static void Gone(ScriptedFileSystemProvider provider, string at)
    {
        foreach (var path in provider.OnDisk.Keys.Where(k => SearchQueryEvaluator.IsUnder(k, at, includeSubdirectories: true)).ToArray())
            provider.OnDisk.Remove(path);
    }

    private static async Task PassAsync(WindowsSearchEngineImpl engine)
    {
        await engine.StartIndexingAsync(Options());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (engine.IsIndexing) await Task.Delay(10, timeout.Token);
    }

    private static async Task ReportAsync(WindowsSearchEngineImpl engine, ScriptedFileSystemProvider provider, params FileChangeEventArgs[] changes)
    {
        var remaining = changes.Length;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler<FileChangeEventArgs> handler = (_, _) => { if (Interlocked.Decrement(ref remaining) == 0) done.TrySetResult(); };
        engine.FileChanged += handler;
        try
        {
            foreach (var change in changes) provider.Report(change);
            await done.Task.WaitAsync(TimeSpan.FromSeconds(15));
        }
        finally { engine.FileChanged -= handler; }
    }

    private static FileChangeEventArgs Created(string path) => new(FileChangeType.Created, path);
    private static FileChangeEventArgs Deleted(string path) => new(FileChangeType.Deleted, path);
    private static FileChangeEventArgs Renamed(string from, string to) => new(FileChangeType.Renamed, to, oldPath: from);

    [Fact]
    public async Task A_Folder_Moved_Into_Another_Folder_Is_In_The_Index_At_Its_New_Path()
    {
        var provider = new ScriptedFileSystemProvider();
        Tree(provider, Root + @"\A", pass: true);
        var (engine, index) = EngineOver(provider);
        using var _ = engine;
        await PassAsync(engine);

        Put(provider, Root + @"\Box", directory: true);
        Gone(provider, Root + @"\A");
        Tree(provider, Root + @"\Box\A");
        await ReportAsync(engine, provider, Created(Root + @"\Box"), Deleted(Root + @"\A"), Created(Root + @"\Box\A"));

        (await index.ContainsAsync(Root + @"\Box\A\inner\f.txt")).Should().BeTrue();
        (await index.ContainsAsync(Root + @"\A\inner\f.txt")).Should().BeFalse();
    }

    [Theory]
    [InlineData(@"C:\")]                    // the old name was lost: the watched root stands in for it
    [InlineData(Root + @"\never-indexed")]  // an old path the index does not hold
    public async Task A_Rename_That_Carries_Nothing_Reads_The_New_Path(string oldPath)
    {
        var provider = new ScriptedFileSystemProvider();
        Put(provider, @"C:\", directory: true);
        Put(provider, Root + @"\keep.txt", pass: true);
        var (engine, index) = EngineOver(provider);
        using var _ = engine;
        await PassAsync(engine);

        Tree(provider, Root + @"\Box");
        await ReportAsync(engine, provider, Renamed(oldPath, Root + @"\Box"));

        (await index.ContainsAsync(Root + @"\Box\inner\f.txt")).Should().BeTrue();
        (await index.ContainsAsync(Root + @"\keep.txt")).Should().BeTrue();
    }

    [Fact]
    public async Task A_Rename_Of_A_Held_Folder_Is_A_Move_And_Lists_Nothing()
    {
        var provider = new ScriptedFileSystemProvider();
        Tree(provider, Root + @"\A", pass: true);
        var (engine, index) = EngineOver(provider);
        using var _ = engine;
        await PassAsync(engine);

        Gone(provider, Root + @"\A");
        Tree(provider, Root + @"\Ax");
        await ReportAsync(engine, provider, Renamed(Root + @"\A", Root + @"\Ax"));

        (await index.ContainsAsync(Root + @"\Ax\inner\f.txt")).Should().BeTrue();
        provider.Listings.Should().BeEmpty();
    }

    [Fact]
    public async Task A_Rename_Of_A_Folder_Whose_Contents_Were_Reported_Too_Late_To_Look_At_Reads_The_New_Path()
    {
        var provider = new ScriptedFileSystemProvider();
        Tree(provider, Root + @"\A", pass: true);
        var (engine, index) = EngineOver(provider);
        using var _ = engine;
        await PassAsync(engine);

        // Box is seen while it is still empty …
        Put(provider, Root + @"\Box", directory: true);
        await ReportAsync(engine, provider, Created(Root + @"\Box"));

        // … and by the time A's arrival in it is applied, Box is called A.
        Gone(provider, Root + @"\Box");
        Gone(provider, Root + @"\A");
        Put(provider, Root + @"\A", directory: true);
        Tree(provider, Root + @"\A\A");
        await ReportAsync(engine, provider, Deleted(Root + @"\A"), Created(Root + @"\Box\A"), Renamed(Root + @"\Box", Root + @"\A"));

        (await index.ContainsAsync(Root + @"\A\A\inner\f.txt")).Should().BeTrue();
        (await index.ContainsAsync(Root + @"\Box")).Should().BeFalse();
    }

    [Fact]
    public async Task A_Folder_Made_Again_Over_One_The_Index_Holds_Loses_What_Is_Gone()
    {
        var provider = new ScriptedFileSystemProvider();
        Tree(provider, Root + @"\wrap", pass: true);
        var (engine, index) = EngineOver(provider);
        using var _ = engine;
        await PassAsync(engine);

        Gone(provider, Root + @"\wrap");
        Put(provider, Root + @"\wrap", directory: true);
        Put(provider, Root + @"\wrap\new.txt");
        await ReportAsync(engine, provider, Created(Root + @"\wrap"));

        (await index.ContainsAsync(Root + @"\wrap\inner\f.txt")).Should().BeFalse();
        (await index.ContainsAsync(Root + @"\wrap\new.txt")).Should().BeTrue();
    }

    [Fact]
    public async Task A_Listing_That_Fails_Removes_Nothing()
    {
        var provider = new ScriptedFileSystemProvider();
        Tree(provider, Root + @"\wrap", pass: true);
        var (engine, index) = EngineOver(provider);
        using var _ = engine;
        await PassAsync(engine);

        provider.OnDisk.Remove(Root + @"\wrap\inner\f.txt");
        provider.ThrowInListing = new IOException("scripted");
        provider.Report(Created(Root + @"\wrap"));
        Put(provider, Root + @"\after.txt");
        await ReportAsync(engine, provider, Created(Root + @"\after.txt"));

        (await index.ContainsAsync(Root + @"\wrap\inner\f.txt")).Should().BeTrue();
    }

    [Fact]
    public async Task A_Burst_Beneath_One_New_Folder_Is_Listed_Once()
    {
        var provider = new ScriptedFileSystemProvider();
        var (engine, index) = EngineOver(provider);
        using var _ = engine;
        await PassAsync(engine);

        Tree(provider, Root + @"\Box");
        FileChangeEventArgs[] burst = [Created(Root + @"\Box"), Created(Root + @"\Box"), Created(Root + @"\Box\inner")];
        await Task.Delay(20); // reported before anything is listed
        await ReportAsync(engine, provider, burst);
        provider.Listings.Should().Equal(Root + @"\Box");

        // Removed and made again: what the listing said no longer stands.
        await ReportAsync(engine, provider, Deleted(Root + @"\Box"), Created(Root + @"\Box"));
        provider.Listings.Should().HaveCount(2);
        (await index.ContainsAsync(Root + @"\Box\inner\f.txt")).Should().BeTrue();
    }

    [Fact]
    public async Task A_Folder_Reported_While_A_Pass_Runs_Is_Read_When_It_Has_Ended()
    {
        var provider = new ScriptedFileSystemProvider(startOpen: false);
        var (engine, index) = EngineOver(provider);
        using var _ = engine;
        await engine.StartIndexingAsync(Options());

        Tree(provider, Root + @"\Box");
        await ReportAsync(engine, provider, Created(Root + @"\Box"));
        provider.Listings.Should().BeEmpty();

        provider.Release();
        for (var i = 0; i < 300 && !await index.ContainsAsync(Root + @"\Box\inner\f.txt"); i++) await Task.Delay(20);
        (await index.ContainsAsync(Root + @"\Box\inner\f.txt")).Should().BeTrue();
    }
}
