using FastFind.Interfaces;
using FastFind.Indexing;
using FastFind.Models;
using FastFind.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading.Channels;

namespace FastFind.Windows.Implementation;

/// <summary>
/// Windows-optimized file system provider with NTFS support
/// </summary>
[SupportedOSPlatform("windows")]
internal class WindowsFileSystemProvider : IFileSystemProvider, IAsyncDisposable
{
    private readonly ILogger<WindowsFileSystemProvider> _logger;
    private readonly ConcurrentDictionary<string, FileSystemWatcher> _watchers = new();
    private readonly SemaphoreSlim _enumerationSemaphore;
    private readonly ConcurrentBag<string> _enumerationFailures = new();
    private readonly AsyncFileIOProvider _asyncIOProvider;
    private bool _disposed = false;

    public WindowsFileSystemProvider(ILogger<WindowsFileSystemProvider> logger)
    {
        _logger = logger;
        var maxConcurrentOperations = Environment.ProcessorCount * 2;
        _enumerationSemaphore = new SemaphoreSlim(maxConcurrentOperations, maxConcurrentOperations);
        _asyncIOProvider = new AsyncFileIOProvider(logger as ILogger<AsyncFileIOProvider> ??
            NullLoggerFactory.Instance.CreateLogger<AsyncFileIOProvider>());
    }

    /// <inheritdoc/>
    public PlatformType SupportedPlatform => PlatformType.Windows;

    /// <inheritdoc/>
    public bool IsAvailable => OperatingSystem.IsWindows();

    /// <inheritdoc/>
    public IReadOnlyCollection<string> EnumerationFailures => _enumerationFailures.Distinct().ToArray();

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

        // The list is of this enumeration's failures, not an accumulation across passes.
        _enumerationFailures.Clear();

        // .NET 10 최적화된 고성능 아키텍처 - 백프레셔 지원
        var channelOptions = new BoundedChannelOptions(1000) // 적절한 버퍼 크기
        {
            FullMode = BoundedChannelFullMode.Wait, // 백프레셔: 생산자 대기
            SingleReader = true,
            SingleWriter = false,
            AllowSynchronousContinuations = false // .NET 10 범용 방식
        };
        var channel = Channel.CreateBounded<FileItem>(channelOptions);

        // The producer belongs to this pass, not to the caller's token: a consumer that stops reading
        // (a file cap, a stop request, disposal) must be able to end it. Linked to the caller's token so
        // that cancelling from outside still ends it too.
        using var passCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var passToken = passCancellation.Token;

        // 생산자 작업을 별도 태스크로 실행. Not started with a token: the body must always run so that
        // it always completes the channel.
        var producerTask = Task.Run(async () =>
        {
            try
            {
                await ProduceFileItemsUltraFastAsync(locationArray, options, channel.Writer, passToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // 정상적인 취소
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Producer error");
            }
            finally
            {
                // 반드시 채널 완료 처리
                try { channel.Writer.Complete(); } catch { }
            }
        }, CancellationToken.None);

        try
        {
            // 소비자: 간단하고 빠른 읽기
            await foreach (var item in channel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                yield return item;
            }
        }
        finally
        {
            // The pass is over, however the consumer left it. Cancel the producer and wait for it to
            // finish — not for a second and then walk away, which left it parked on the full channel,
            // holding its directories, while the next pass began beside it. Its work is cooperative
            // (the walk checks the token on every entry, the channel writes take it), so this ends
            // promptly; it does not swallow a producer that never ends.
            passCancellation.Cancel();
            try
            {
                await producerTask.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Producer ended with an error while the pass was closing");
            }
        }
    }

    // 초고속 생산자 - 모든 성능 최적화 적용
    private async Task ProduceFileItemsUltraFastAsync(
        string[] locations,
        IndexingOptions options,
        ChannelWriter<FileItem> writer,
        CancellationToken cancellationToken)
    {
        try
        {
            // CPU 코어 × 2배 병렬도 (최대 성능)
            var parallelOptions = new ParallelOptions
            {
                CancellationToken = cancellationToken,
                MaxDegreeOfParallelism = Environment.ProcessorCount * 2
            };

            // 병렬로 각 위치 처리
            await Parallel.ForEachAsync(locations, parallelOptions, async (location, ct) =>
            {
                if (ct.IsCancellationRequested || _disposed)
                    return;

                try
                {
                    // 로컬 버퍼로 배치 처리
                    var localBuffer = new List<FileItem>(1000);

                    // 동기 방식으로 직접 열거 (비동기 오버헤드 제거)
                    foreach (var item in EnumerateLocationSync(location, options, ct))
                    {
                        if (ct.IsCancellationRequested)
                            break;

                        localBuffer.Add(item);

                        // 1000개씩 배치로 채널에 쓰기
                        if (localBuffer.Count >= 1000)
                        {
                            await WriteBufferToChannelAsync(localBuffer, writer, ct).ConfigureAwait(false);
                            localBuffer.Clear();
                        }
                    }

                    // 남은 항목들 처리
                    if (localBuffer.Count > 0)
                    {
                        await WriteBufferToChannelAsync(localBuffer, writer, ct).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException)
                {
                    // 정상적인 취소
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Error processing location: {Location}", location);
                    _enumerationFailures.Add(location);
                }
            });
        }
        catch (OperationCanceledException)
        {
            // 정상적인 취소
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Producer error");
        }
    }

    // 동기 방식으로 직접 열거 (비동기 오버헤드 제거)
    private IEnumerable<FileItem> EnumerateLocationSync(string location, IndexingOptions options, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
            yield break;

        if (!Directory.Exists(location))
        {
            _enumerationFailures.Add(location);
            yield break;
        }

        // One directory open at a time, excluded directories not entered: see DirectoryWalk.
        var walk = new DirectoryWalk(options);

        foreach (var filePath in walk.Enumerate(location, cancellationToken))
        {
            var fileItem = CreateFileItemSync(filePath);
            if (fileItem != null && IndexingAdmission.Admits(fileItem, options))
            {
                yield return fileItem;
            }
        }
    }

    // 동기 파일 아이템 생성 - 최고 성능
    private static FileItem? CreateFileItemSync(string filePath)
    {
        try
        {
            // 한 번의 호출로 파일/디렉토리 구분
            var attributes = File.GetAttributes(filePath);
            var isDirectory = (attributes & FileAttributes.Directory) != 0;

            if (isDirectory)
            {
                var dirInfo = new DirectoryInfo(filePath);
                return new FileItem
                {
                    FullPath = dirInfo.FullName,
                    Name = dirInfo.Name,
                    DirectoryPath = dirInfo.Parent?.FullName ?? string.Empty,
                    Extension = string.Empty,
                    Size = 0,
                    CreatedTime = dirInfo.CreationTime,
                    ModifiedTime = dirInfo.LastWriteTime,
                    AccessedTime = dirInfo.LastAccessTime,
                    Attributes = attributes,
                    DriveLetter = dirInfo.FullName.Length > 0 ? dirInfo.FullName[0] : '\0'
                };
            }
            else
            {
                var fileInfo = new FileInfo(filePath);
                return new FileItem
                {
                    FullPath = fileInfo.FullName,
                    Name = fileInfo.Name,
                    DirectoryPath = fileInfo.DirectoryName ?? string.Empty,
                    Extension = fileInfo.Extension,
                    Size = fileInfo.Length,
                    CreatedTime = fileInfo.CreationTime,
                    ModifiedTime = fileInfo.LastWriteTime,
                    AccessedTime = fileInfo.LastAccessTime,
                    Attributes = attributes,
                    DriveLetter = fileInfo.FullName.Length > 0 ? fileInfo.FullName[0] : '\0'
                };
            }
        }
        catch
        {
            return null;
        }
    }

    // .NET 10 백프레셔 지원 고효율 채널 쓰기
    private static async ValueTask WriteBufferToChannelAsync(List<FileItem> buffer, ChannelWriter<FileItem> writer, CancellationToken cancellationToken)
    {
        try
        {
            foreach (var item in buffer)
            {
                if (cancellationToken.IsCancellationRequested)
                    break;

                // 백프레셔 지원: 채널이 가득 차면 대기
                while (await writer.WaitToWriteAsync(cancellationToken).ConfigureAwait(false))
                {
                    if (writer.TryWrite(item))
                        break; // 성공적으로 쓰기 완료

                    // 실패 시 잠시 대기 후 재시도 (백프레셔)
                    await Task.Delay(1, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 정상적인 취소
        }
        catch (InvalidOperationException)
        {
            // 채널이 닫힌 경우 - 정상 종료
        }
    }

    /// <inheritdoc/>
    public Task<FileAttributes?> GetAttributesAsync(string path, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        return Task.FromResult(DirectAttributes.Read(path));
    }

    /// <inheritdoc/>
    public async Task<FileItem?> GetFileInfoAsync(string filePath, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();

        if (cancellationToken.IsCancellationRequested)
            return null;

        try
        {
            return await Task.Run(() =>
            {
                // Check cancellation before doing I/O operations
                cancellationToken.ThrowIfCancellationRequested();

                if (!File.Exists(filePath) && !Directory.Exists(filePath))
                    return null;

                var info = new FileInfo(filePath);
                if (!info.Exists)
                {
                    var dirInfo = new DirectoryInfo(filePath);
                    if (!dirInfo.Exists)
                        return null;

                    return CreateFileItemFromDirectoryInfo(dirInfo);
                }

                return CreateFileItemFromFileInfo(info);
            }, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            _logger.LogDebug("GetFileInfo cancelled for: {FilePath}", filePath);
            return null;
        }
        catch (Exception ex) when (!(ex is OperationCanceledException))
        {
            _logger.LogDebug(ex, "Error getting file info for: {FilePath}", filePath);
            return null;
        }
    }

    /// <inheritdoc/>
    public async Task<IEnumerable<Interfaces.DriveInfo>> GetAvailableLocationsAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();

        return await Task.Run(() =>
        {
            var drives = new List<Interfaces.DriveInfo>();

            foreach (var drive in System.IO.DriveInfo.GetDrives())
            {
                try
                {
                    if (!drive.IsReady)
                        continue;

                    drives.Add(new Interfaces.DriveInfo
                    {
                        Name = drive.Name,
                        Label = drive.VolumeLabel,
                        FileSystem = drive.DriveFormat,
                        TotalSize = drive.TotalSize,
                        AvailableSpace = drive.AvailableFreeSpace,
                        IsReady = drive.IsReady,
                        DriveType = ConvertDriveType(drive.DriveType)
                    });
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Error getting info for drive: {DriveName}", drive.Name);
                }
            }

            return drives.AsEnumerable();
        }, cancellationToken);
    }

    /// <inheritdoc/>
    public async IAsyncEnumerable<FileChangeEventArgs> MonitorChangesAsync(
        IEnumerable<string> locations,
        MonitoringOptions options,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();

        var loss = new ChangeLoss();
        var changeQueue = new PendingChanges(MaxPendingChanges, loss);
        var watchers = new List<FileSystemWatcher>();

        try
        {
            // Set up file system watchers
            foreach (var location in locations)
            {
                if (!Directory.Exists(location))
                    continue;

                var watcher = new FileSystemWatcher(location)
                {
                    IncludeSubdirectories = options.IncludeSubdirectories,
                    InternalBufferSize = options.BufferSize,
                    NotifyFilter = GetNotifyFilters(options)
                };

                if (options.MonitorCreation)
                    watcher.Created += (s, e) => EnqueueChange(changeQueue, location, FileChangeType.Created, e.FullPath);

                if (options.MonitorModification)
                    watcher.Changed += (s, e) => EnqueueChange(changeQueue, location, FileChangeType.Modified, e.FullPath);

                if (options.MonitorDeletion)
                    watcher.Deleted += (s, e) => EnqueueChange(changeQueue, location, FileChangeType.Deleted, e.FullPath);

                if (options.MonitorRename)
                    watcher.Renamed += (s, e) => EnqueueRename(changeQueue, location, e.OldFullPath, e.FullPath);

                // An overflowed or failed watcher has lost events; what they changed has to be looked for.
                watcher.Error += (s, e) =>
                {
                    loss.Lost(location);
                    _logger.LogWarning(e.GetException(),
                        "The file system watcher for {Location} reported an error; changes were missed", location);
                };

                loss.Seen(location);
                watcher.EnableRaisingEvents = true;
                watchers.Add(watcher);
                _watchers[location] = watcher;

                _logger.LogDebug("Started monitoring: {Location}", location);
            }

            // Process changes
            var lastChangeTime = DateTime.MinValue;
            var debounceInterval = options.DebounceInterval;

            while (!cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(100, cancellationToken).ConfigureAwait(false);

                var currentTime = DateTime.Now;
                if (currentTime - lastChangeTime < debounceInterval)
                    continue;

                var dropped = changeQueue.TakeDropped();
                if (dropped > 0)
                {
                    _logger.LogWarning(
                        "{Dropped} file system changes were dropped because processing fell behind (more than {Limit} pending)",
                        dropped, MaxPendingChanges);
                }

                foreach (var lost in loss.Take())
                    yield return lost;

                while (changeQueue.TryDequeue(out var change))
                {
                    var scoped = FileChangeScope.RestrictToIncluded(change, options.ExcludedPaths);
                    if (scoped is not null)
                    {
                        yield return scoped;
                        lastChangeTime = currentTime;
                    }
                }
            }
        }
        finally
        {
            // Clean up watchers
            foreach (var watcher in watchers)
            {
                try
                {
                    watcher.EnableRaisingEvents = false;
                    watcher.Dispose();
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Error disposing file system watcher");
                }
            }

            foreach (var location in locations)
            {
                _watchers.TryRemove(location, out _);
            }
        }
    }

    /// <inheritdoc/>
    public async Task<bool> ExistsAsync(string path, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();

        return await Task.Run(() => File.Exists(path) || Directory.Exists(path), cancellationToken);
    }

    /// <inheritdoc/>
    public async Task<string> GetFileSystemTypeAsync(string path, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();

        return await Task.Run(() =>
        {
            try
            {
                var rootPath = Path.GetPathRoot(path);
                if (string.IsNullOrEmpty(rootPath))
                    return "Unknown";

                var drive = new System.IO.DriveInfo(rootPath);
                return drive.DriveFormat;
            }
            catch
            {
                return "Unknown";
            }
        }, cancellationToken);
    }

    /// <inheritdoc/>
    public ProviderPerformance GetPerformanceInfo()
    {
        return new ProviderPerformance
        {
            EstimatedFilesPerSecond = CanAccessMasterFileTable() ? 100000 : 50000, // 성능 향상 반영
            SupportsFastEnumeration = true,
            SupportsNativeMonitoring = true,
            MemoryOverheadPerFile = 150, // 최적화로 메모리 사용량 감소
            Priority = CanAccessMasterFileTable() ? 100 : 90
        };
    }

    /// <summary>
    /// Checks if the current process can access the Master File Table
    /// </summary>
    /// <returns>True if MFT access is available</returns>
    public static bool CanAccessMasterFileTable()
    {
        try
        {
            // Try to open a volume handle (requires elevated privileges)
            var volumeHandle = CreateFile(
                @"\\.\C:",
                0x80000000, // GENERIC_READ
                0x01 | 0x02, // FILE_SHARE_READ | FILE_SHARE_WRITE
                IntPtr.Zero,
                3, // OPEN_EXISTING
                0,
                IntPtr.Zero);

            if (volumeHandle != INVALID_HANDLE_VALUE)
            {
                CloseHandle(volumeHandle);
                return true;
            }
        }
        catch
        {
            // Ignore exceptions
        }

        return false;
    }

    private static FileItem CreateFileItemFromFileInfo(FileInfo info)
    {
        return new FileItem
        {
            FullPath = info.FullName,
            Name = info.Name,
            DirectoryPath = info.DirectoryName ?? string.Empty,
            Extension = info.Extension,
            Size = info.Length,
            CreatedTime = info.CreationTime,
            ModifiedTime = info.LastWriteTime,
            AccessedTime = info.LastAccessTime,
            Attributes = info.Attributes,
            DriveLetter = info.FullName.Length > 0 ? info.FullName[0] : '\0'
        };
    }

    private static FileItem CreateFileItemFromDirectoryInfo(DirectoryInfo info)
    {
        return new FileItem
        {
            FullPath = info.FullName,
            Name = info.Name,
            DirectoryPath = info.Parent?.FullName ?? string.Empty,
            Extension = string.Empty,
            Size = 0,
            CreatedTime = info.CreationTime,
            ModifiedTime = info.LastWriteTime,
            AccessedTime = info.LastAccessTime,
            Attributes = info.Attributes,
            DriveLetter = info.FullName.Length > 0 ? info.FullName[0] : '\0'
        };
    }

    private static FastFind.Interfaces.DriveType ConvertDriveType(System.IO.DriveType driveType)
    {
        return driveType switch
        {
            System.IO.DriveType.Fixed => FastFind.Interfaces.DriveType.Fixed,
            System.IO.DriveType.Removable => FastFind.Interfaces.DriveType.Removable,
            System.IO.DriveType.Network => FastFind.Interfaces.DriveType.Network,
            System.IO.DriveType.Ram => FastFind.Interfaces.DriveType.Ram,
            _ => FastFind.Interfaces.DriveType.Unknown
        };
    }

    private static NotifyFilters GetNotifyFilters(MonitoringOptions options)
    {
        var filters = NotifyFilters.Attributes;

        if (options.MonitorCreation || options.MonitorDeletion)
            filters |= NotifyFilters.FileName | NotifyFilters.DirectoryName;

        if (options.MonitorModification)
            filters |= NotifyFilters.LastWrite | NotifyFilters.Size;

        if (options.MonitorRename)
            filters |= NotifyFilters.FileName | NotifyFilters.DirectoryName;

        return filters;
    }

    /// <summary>
    /// How many watcher events may wait for the monitoring loop. The engine's own channel is bounded and makes
    /// the loop wait when processing falls behind; without a bound here that backpressure turned into an
    /// unbounded queue of events in memory. Past the bound an event is dropped and counted, and the loop says so.
    /// </summary>
    internal const int MaxPendingChanges = 100_000;

    private static void EnqueueChange(PendingChanges queue, string location, FileChangeType changeType, string path)
    {
        queue.Loss.Seen(location);
        queue.Enqueue(new FileChangeEventArgs(changeType, path));
    }

    private static void EnqueueRename(PendingChanges queue, string location, string oldPath, string newPath)
    {
        queue.Loss.Seen(location);
        queue.Enqueue(new FileChangeEventArgs(FileChangeType.Renamed, newPath, null, oldPath));
    }

    /// <summary>A queue of watcher events with a bound; events past it are counted, not kept.</summary>
    internal sealed class PendingChanges
    {
        private readonly ConcurrentQueue<FileChangeEventArgs> _queue = new();
        private readonly int _limit;
        private int _pending;
        private long _dropped;

        public PendingChanges(int limit, ChangeLoss? loss = null)
        {
            _limit = limit;
            Loss = loss ?? new ChangeLoss();
        }

        /// <summary>Told of every change that is not kept.</summary>
        public ChangeLoss Loss { get; }

        public void Enqueue(FileChangeEventArgs change)
        {
            if (Interlocked.Increment(ref _pending) > _limit)
            {
                Interlocked.Decrement(ref _pending);
                Interlocked.Increment(ref _dropped);
                Loss.Dropped(change.Timestamp);
                return;
            }

            _queue.Enqueue(change);
        }

        public bool TryDequeue(out FileChangeEventArgs change)
        {
            if (!_queue.TryDequeue(out change!)) return false;
            Interlocked.Decrement(ref _pending);
            return true;
        }

        /// <summary>The number dropped since the last call.</summary>
        public long TakeDropped() => Interlocked.Exchange(ref _dropped, 0);
    }

    private void ThrowIfDisposed()
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(WindowsFileSystemProvider));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _logger.LogDebug("Disposing WindowsFileSystemProvider (sync)");

        foreach (var watcher in _watchers.Values)
        {
            try
            {
                watcher.EnableRaisingEvents = false;
                watcher.Dispose();
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Error disposing file system watcher");
            }
        }
        _watchers.Clear();

        try { _enumerationSemaphore.Dispose(); }
        catch (Exception ex) { _logger.LogDebug(ex, "Error disposing enumeration semaphore"); }

        try
        {
            _asyncIOProvider.Dispose();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Error disposing async components");
        }

        _logger.LogDebug("WindowsFileSystemProvider disposal completed");
    }

    public async ValueTask DisposeAsync()
    {
        if (!_disposed)
        {
            _disposed = true;

            _logger.LogDebug("Disposing WindowsFileSystemProvider");

            // Stop all file system watchers first - async disposal
            var watcherDisposeErrors = new List<Exception>();
            var disposeTasks = _watchers.Values.Select(async watcher =>
            {
                try
                {
                    watcher.EnableRaisingEvents = false;
                    await Task.Run(() => watcher.Dispose()).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    watcherDisposeErrors.Add(ex);
                    _logger.LogDebug(ex, "Error disposing file system watcher");
                }
            });

            await Task.WhenAll(disposeTasks).ConfigureAwait(false);
            _watchers.Clear();

            // Dispose the semaphore
            try
            {
                await Task.Run(() => _enumerationSemaphore.Dispose()).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Error disposing enumeration semaphore");
            }

            // Dispose async components
            try
            {
                _asyncIOProvider.Dispose();
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Error disposing async components");
            }

            if (watcherDisposeErrors.Count != 0)
            {
                _logger.LogWarning("Encountered {ErrorCount} errors while disposing file system watchers", watcherDisposeErrors.Count);
            }

            _logger.LogDebug("WindowsFileSystemProvider disposal completed");
        }
    }

    #region P/Invoke declarations for NTFS access

    private const int INVALID_HANDLE_VALUE = -1;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateFile(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    #endregion
}