using FastFind.Indexing;
using FastFind.Interfaces;
using FastFind.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Threading.Channels;

namespace FastFind.Unix.Common;

/// <summary>
/// What the Linux and macOS providers share: the breadth-first enumeration with its channel of workers, the single-path
/// queries, the file watchers, and how a file or directory becomes a <see cref="FileItem"/>. A platform supplies only what
/// differs - how it finds its mount points and file-system types, and its own figures.
/// </summary>
/// <remarks>
/// The two providers used to carry this as two copies that differed in nothing but their mount discovery, so a rule changed
/// in one had to be changed in the other (a followed-link limit needed both, and nothing but a reader's care kept them alike).
/// What the Linux tests and the provider conformance suite run is now the code macOS runs.
/// </remarks>
internal abstract class UnixFileSystemProvider : IFileSystemProvider
{
    private readonly ConcurrentDictionary<string, FileSystemWatcher> _watchers = new();
    private bool _disposed;

    /// <summary>The logger, named for the concrete provider.</summary>
    protected ILogger Logger { get; }

    protected UnixFileSystemProvider(ILoggerFactory? loggerFactory)
    {
        Logger = (loggerFactory ?? NullLoggerFactory.Instance).CreateLogger(GetType().FullName ?? nameof(UnixFileSystemProvider));
    }

    /// <inheritdoc/>
    public abstract PlatformType SupportedPlatform { get; }

    /// <inheritdoc/>
    public abstract bool IsAvailable { get; }

    /// <summary>What <see cref="GetPerformanceInfo"/> reports as the provider's enumeration rate.</summary>
    protected abstract int ExpectedFilesPerSecond { get; }

    private readonly ConcurrentBag<string> _enumerationFailures = new();

    /// <inheritdoc/>
    public IReadOnlyCollection<string> EnumerationFailures => _enumerationFailures.Distinct().ToArray();

    /// <inheritdoc/>
    public abstract Task<IEnumerable<Interfaces.DriveInfo>> GetAvailableLocationsAsync(CancellationToken cancellationToken = default);

    /// <inheritdoc/>
    public abstract Task<string> GetFileSystemTypeAsync(string path, CancellationToken cancellationToken = default);

    /// <inheritdoc/>
    public async IAsyncEnumerable<FileItem> EnumerateFilesAsync(
        IEnumerable<string> locations,
        IndexingOptions options,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();

        if (cancellationToken.IsCancellationRequested)
            yield break;

        var locationArray = locations.ToArray();
        if (locationArray.Length == 0)
            yield break;

        var channelOptions = new BoundedChannelOptions(1000)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false,
            AllowSynchronousContinuations = false
        };
        var channel = Channel.CreateBounded<FileItem>(channelOptions);

        var producerTask = Task.Run(async () =>
        {
            try
            {
                await ProduceFileItemsAsync(locationArray, options, channel.Writer, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Normal cancellation
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, "Error during file enumeration");
            }
            finally
            {
                try { channel.Writer.Complete(); } catch { }
            }
        }, cancellationToken);

        try
        {
            await foreach (var item in channel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                yield return item;
            }
        }
        finally
        {
            try
            {
                await producerTask.WaitAsync(TimeSpan.FromSeconds(2), CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch
            {
                // Timeout or other exception — ignore during cleanup
            }
        }
    }

    /// <summary>
    /// Producer that enumerates files using parallel BFS traversal with Channel-based work-stealing.
    /// Directories at depth &lt;= 2 are dispatched to a work queue for parallel processing;
    /// deeper directories are traversed inline.
    /// </summary>
    private async Task ProduceFileItemsAsync(
        string[] locations,
        IndexingOptions options,
        ChannelWriter<FileItem> writer,
        CancellationToken cancellationToken)
    {
        // The list is of this enumeration's failures, not an accumulation across passes.
        _enumerationFailures.Clear();

        var maxParallelism = Math.Max(1, options.ParallelThreads);
        var workChannel = Channel.CreateUnbounded<(string Path, int Depth, int LinkHops)>(
            new UnboundedChannelOptions { SingleReader = false, SingleWriter = false });

        var pendingWork = new int[] { 0 };

        // Seed the work channel with root locations
        foreach (var location in locations)
        {
            if (Directory.Exists(location))
            {
                Interlocked.Increment(ref pendingWork[0]);
                await workChannel.Writer.WriteAsync((location, 0, 0), cancellationToken)
                    .ConfigureAwait(false);
            }
            else
            {
                // Asked for and not there: the index will lack it, and the caller should be able to tell.
                _enumerationFailures.Add(location);
            }
        }

        var allDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var workers = new Task[maxParallelism];
        for (int i = 0; i < maxParallelism; i++)
        {
            workers[i] = Task.Run(async () =>
            {
                try
                {
                    while (!cancellationToken.IsCancellationRequested)
                    {
                        (string dirPath, int depth, int linkHops) item;
                        try
                        {
                            // Try to read from work channel with a timeout to detect completion
                            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                            timeoutCts.CancelAfter(TimeSpan.FromMilliseconds(100));
                            item = await workChannel.Reader.ReadAsync(timeoutCts.Token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                        {
                            // Timeout — check if all dispatched work has been processed
                            if (Volatile.Read(ref pendingWork[0]) == 0)
                            {
                                allDone.TrySetResult();
                                return;
                            }
                            continue;
                        }

                        try
                        {
                            await ProcessDirectoryAsync(
                                item.dirPath, item.depth, item.linkHops, options, writer, workChannel.Writer, pendingWork, cancellationToken)
                                .ConfigureAwait(false);
                        }
                        catch (OperationCanceledException)
                        {
                            // Normal cancellation
                        }
                        catch (UnauthorizedAccessException)
                        {
                            Logger.LogDebug("Access denied: {Path}", item.dirPath);
                        }
                        catch (Exception ex)
                        {
                            Logger.LogWarning(ex, "Error processing directory: {Path}", item.dirPath);
                        }
                        finally
                        {
                            if (Interlocked.Decrement(ref pendingWork[0]) == 0)
                            {
                                allDone.TrySetResult();
                            }
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    // Worker cancelled
                }
                catch (ChannelClosedException)
                {
                    // Channel closed
                }
            }, cancellationToken);
        }

        // Wait for all work to complete or cancellation
        await Task.WhenAny(allDone.Task, Task.Delay(Timeout.Infinite, cancellationToken))
            .ConfigureAwait(false);

        workChannel.Writer.TryComplete();

        try
        {
            await Task.WhenAll(workers).WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch
        {
            // Timeout or cancellation during shutdown
        }
    }

    /// <summary>
    /// Processes a single directory: enumerates its entries,
    /// writes FileItems to the output channel, and dispatches subdirectories.
    /// Directories at depth &lt;= 2 are dispatched to the work queue;
    /// deeper directories are traversed inline.
    /// </summary>
    private async Task ProcessDirectoryAsync(
        string dirPath,
        int depth,
        int linkHops,
        IndexingOptions options,
        ChannelWriter<FileItem> output,
        ChannelWriter<(string Path, int Depth, int LinkHops)> workQueue,
        int[] pendingWork,
        CancellationToken cancellationToken)
    {
        if (options.MaxDepth.HasValue && depth > options.MaxDepth.Value)
            return;

        DirectoryInfo dirInfo;
        try
        {
            dirInfo = new DirectoryInfo(dirPath);
            if (!dirInfo.Exists)
                return;
        }
        catch
        {
            return;
        }

        IEnumerable<FileSystemInfo> entries;
        try
        {
            entries = dirInfo.EnumerateFileSystemInfos();
        }
        catch (UnauthorizedAccessException)
        {
            Logger.LogDebug("Access denied enumerating: {Path}", dirPath);
            return;
        }
        catch (DirectoryNotFoundException)
        {
            return;
        }
        catch (IOException ex)
        {
            Logger.LogDebug(ex, "IO error enumerating: {Path}", dirPath);
            return;
        }

        foreach (var entry in entries)
        {
            if (cancellationToken.IsCancellationRequested)
                return;

            try
            {
                // What an index admits (hidden, excluded paths and extensions, size) is IndexingAdmission, applied
                // below to the item itself: the same definition the engine uses for a change the monitor reports.
                // "Hidden" is the item's Hidden attribute, which .NET sets for a dot-name on every Unix and, on
                // macOS, for the BSD hidden flag as well.

                // A symlink is an entry like any other: it is listed, so it can be found by name. What it
                // points at is not entered unless following was asked for (below); the target is indexed where
                // it really is. (It used to be skipped altogether, which hid the name as well as the way in.)
                var isLink = entry.LinkTarget != null;

                bool isDirectory = entry is DirectoryInfo;

                if (isDirectory)
                {
                    var subDir = (DirectoryInfo)entry;

                    var dirItem = CreateFileItem(subDir);
                    if (!IndexingAdmission.Admits(dirItem, options))
                        continue;

                    await output.WriteAsync(dirItem, cancellationToken).ConfigureAwait(false);

                    // Listed, not entered: a link is entered only when following was asked for, and then only so
                    // far - a link back to an ancestor would otherwise be walked again beneath itself until the
                    // operating system refuses the path. The limit is IndexingAdmission's, as on Windows.
                    if (isLink && (!options.FollowSymlinks || linkHops >= IndexingAdmission.MaxLinkHops))
                        continue;

                    var subDirLinkHops = isLink ? linkHops + 1 : linkHops;

                    // Dispatch or inline traversal based on depth
                    if (depth <= 2)
                    {
                        // Dispatch to work queue for parallel processing
                        Interlocked.Increment(ref pendingWork[0]);
                        await workQueue.WriteAsync((subDir.FullName, depth + 1, subDirLinkHops), cancellationToken)
                            .ConfigureAwait(false);
                    }
                    else
                    {
                        // Inline traversal for deeper directories
                        await ProcessDirectoryAsync(
                            subDir.FullName, depth + 1, subDirLinkHops, options, output, workQueue, pendingWork, cancellationToken)
                            .ConfigureAwait(false);
                    }
                }
                else if (entry is FileInfo fileInfo)
                {
                    var item = CreateFileItem(fileInfo);
                    if (!IndexingAdmission.Admits(item, options))
                        continue;

                    await output.WriteAsync(item, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (UnauthorizedAccessException)
            {
                // Skip inaccessible entries
            }
            catch (IOException)
            {
                // Skip entries with IO errors
            }
        }
    }

    /// <inheritdoc/>
    public Task<FileAttributes?> GetAttributesAsync(string path, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        return Task.FromResult(DirectAttributes.Read(path));
    }

    /// <inheritdoc/>
    public Task<FileItem?> GetFileInfoAsync(string filePath, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();

        try
        {
            if (File.Exists(filePath))
            {
                var info = new FileInfo(filePath);
                return Task.FromResult<FileItem?>(CreateFileItem(info));
            }

            if (Directory.Exists(filePath))
            {
                var info = new DirectoryInfo(filePath);
                return Task.FromResult<FileItem?>(CreateFileItem(info));
            }
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Error getting file info: {Path}", filePath);
        }

        return Task.FromResult<FileItem?>(null);
    }

    /// <inheritdoc/>
    public async IAsyncEnumerable<FileChangeEventArgs> MonitorChangesAsync(
        IEnumerable<string> locations,
        MonitoringOptions options,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();

        var channelOptions = new BoundedChannelOptions(MaxPendingChanges)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        };
        var loss = new ChangeLoss();
        var channel = Channel.CreateBounded<FileChangeEventArgs>(channelOptions, dropped => loss.Dropped(dropped.Timestamp));

        var watchers = new List<FileSystemWatcher>();

        try
        {
            foreach (var location in locations)
            {
                if (!Directory.Exists(location))
                    continue;

                void Report(FileChangeEventArgs change)
                {
                    loss.Seen(location);
                    channel.Writer.TryWrite(change);
                }

                var watcher = new FileSystemWatcher(location)
                {
                    IncludeSubdirectories = options.IncludeSubdirectories,
                    InternalBufferSize = Math.Max(4096, options.BufferSize),
                    EnableRaisingEvents = false
                };

                var notifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName;
                if (options.MonitorModification)
                    notifyFilter |= NotifyFilters.LastWrite | NotifyFilters.Size;
                watcher.NotifyFilter = notifyFilter;

                if (options.MonitorCreation || options.MonitorModification)
                {
                    watcher.Created += (_, e) => Report(new FileChangeEventArgs(FileChangeType.Created, e.FullPath));
                    watcher.Changed += (_, e) => Report(new FileChangeEventArgs(FileChangeType.Modified, e.FullPath));
                }

                if (options.MonitorDeletion)
                {
                    watcher.Deleted += (_, e) => Report(new FileChangeEventArgs(FileChangeType.Deleted, e.FullPath));
                }

                if (options.MonitorRename)
                {
                    watcher.Renamed += (_, e) =>
                        Report(new FileChangeEventArgs(FileChangeType.Renamed, e.FullPath, oldPath: e.OldFullPath));
                }

                watcher.Error += (_, e) =>
                {
                    // The reader looks for losses after each item; this one only wakes it.
                    loss.Lost(location);
                    channel.Writer.TryWrite(new LostChanges(location, DateTime.UtcNow));
                    Logger.LogWarning(e.GetException(), "FileSystemWatcher error for: {Path}", location);
                };

                loss.Seen(location);
                watcher.EnableRaisingEvents = true;
                watchers.Add(watcher);
                _watchers.TryAdd(location, watcher);
            }

            await foreach (var change in channel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                foreach (var lost in loss.Take())
                    yield return lost;

                if (change is LostChanges)
                    continue;

                var scoped = FileChangeScope.RestrictToIncluded(change, options.ExcludedPaths);
                if (scoped is not null)
                    yield return scoped;
            }
        }
        finally
        {
            foreach (var watcher in watchers)
            {
                try
                {
                    watcher.EnableRaisingEvents = false;
                    _watchers.TryRemove(watcher.Path, out _);
                    watcher.Dispose();
                }
                catch
                {
                    // Ignore cleanup errors
                }
            }
        }
    }

    /// <inheritdoc/>
    public Task<bool> ExistsAsync(string path, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        var exists = File.Exists(path) || Directory.Exists(path);
        return Task.FromResult(exists);
    }

    /// <inheritdoc/>
    public ProviderPerformance GetPerformanceInfo()
    {
        return new ProviderPerformance
        {
            EstimatedFilesPerSecond = ExpectedFilesPerSecond,
            SupportsFastEnumeration = false,
            SupportsNativeMonitoring = true,
            MemoryOverheadPerFile = 200,
            Priority = 50
        };
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        foreach (var kvp in _watchers)
        {
            try
            {
                kvp.Value.EnableRaisingEvents = false;
                kvp.Value.Dispose();
            }
            catch
            {
                // Ignore cleanup errors
            }
        }
        _watchers.Clear();
    }

    // ────────────────────────────── Private Helpers ──────────────────────────────

    private static FileItem CreateFileItem(FileInfo fileInfo)
    {
        return new FileItem
        {
            FullPath = fileInfo.FullName,
            Name = fileInfo.Name,
            DirectoryPath = fileInfo.DirectoryName ?? "/",
            Extension = fileInfo.Extension,
            Size = TryGetFileSize(fileInfo),
            CreatedTime = fileInfo.CreationTimeUtc,
            ModifiedTime = fileInfo.LastWriteTimeUtc,
            AccessedTime = fileInfo.LastAccessTimeUtc,
            Attributes = fileInfo.Attributes,
            DriveLetter = '/',
            FileRecordNumber = null
        };
    }

    private static FileItem CreateFileItem(DirectoryInfo dirInfo)
    {
        return new FileItem
        {
            FullPath = dirInfo.FullName,
            Name = dirInfo.Name,
            DirectoryPath = dirInfo.Parent?.FullName ?? "/",
            Extension = string.Empty,
            Size = 0,
            CreatedTime = dirInfo.CreationTimeUtc,
            ModifiedTime = dirInfo.LastWriteTimeUtc,
            AccessedTime = dirInfo.LastAccessTimeUtc,
            Attributes = dirInfo.Attributes,
            DriveLetter = '/',
            FileRecordNumber = null
        };
    }

    private static long TryGetFileSize(FileInfo fileInfo)
    {
        try
        {
            return fileInfo.Length;
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>
    /// How many reported changes may wait for the engine. Past it the oldest is dropped and what it changed is looked for
    /// (<see cref="ChangeLoss"/>); unpacking an archive reports thousands within a moment.
    /// </summary>
    internal const int MaxPendingChanges = 10_000;

    protected static Interfaces.DriveType MapDriveType(System.IO.DriveType driveType)
    {
        return driveType switch
        {
            System.IO.DriveType.Fixed => Interfaces.DriveType.Fixed,
            System.IO.DriveType.Removable => Interfaces.DriveType.Removable,
            System.IO.DriveType.Network => Interfaces.DriveType.Network,
            System.IO.DriveType.Ram => Interfaces.DriveType.Ram,
            _ => Interfaces.DriveType.Unknown
        };
    }

    protected void ThrowIfDisposed()
    {
        if (_disposed)
            throw new ObjectDisposedException(GetType().Name);
    }
}
