using FastFind.Interfaces;
using FastFind.Indexing;
using FastFind.Models;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.Versioning;
using System.Threading.Channels;
using System.Buffers;

namespace FastFind.Windows.Implementation;

/// <summary>
/// Windows-optimized search engine implementation with .NET 10 performance enhancements
/// </summary>
[SupportedOSPlatform("windows")]
internal class WindowsSearchEngineImpl : ISearchEngine
{
    private readonly IFileSystemProvider _fileSystemProvider;
    private readonly ISearchIndex _searchIndex;
    private readonly ILogger<WindowsSearchEngineImpl> _logger;
    private readonly WindowsSearchEngineOptions _options;

    // .NET 10: Enhanced concurrent collections and performance monitoring
    private readonly ConcurrentDictionary<string, SearchStatistics> _searchStats = new();
    private readonly object _statisticsLock = new();
    // Engine lifetime CTS — cancelled only on Dispose, drives _fileChangeProcessingTask
    private readonly CancellationTokenSource _engineLifetimeCts = new();
    // Per-run CTS — replaced on each StartIndexingAsync, cancelled on StopIndexingAsync
    private CancellationTokenSource? _runCts;
    private readonly object _runLock = new();

    // .NET 10: Channel-based high-performance communication
    private readonly Channel<FileChangeEventArgs> _fileChangeChannel;
    private readonly ChannelWriter<FileChangeEventArgs> _fileChangeWriter;
    private readonly ChannelReader<FileChangeEventArgs> _fileChangeReader;

    // .NET 10: Memory management and buffer pooling
    private readonly ArrayPool<byte> _bufferPool = ArrayPool<byte>.Shared;
    private readonly SimpleObjectPool<List<FileItem>> _listPool;

    private IndexingOptions? _currentIndexingOptions;

    // How the last pass that ended did end, for GetIndexingStatisticsAsync. One reference, replaced whole,
    // so a reader never sees an outcome from one pass beside the failures of another.
    private sealed record RunSummary(
        IndexingRunOutcome Outcome, IReadOnlyList<string> FailedLocations, TimeSpan Duration, long Items);

    private volatile RunSummary? _lastRun;
    private long _indexingOperations;

    /// <summary>
    /// Records how a pass ended. <paramref name="completedNormally"/> is whether the provider's
    /// enumeration ran to the end, so the locations it could not read are meaningful.
    /// </summary>
    private void RecordRun(IndexingRunOutcome outcome, long items, TimeSpan duration, bool completedNormally)
    {
        IReadOnlyList<string> failed = Array.Empty<string>();
        if (completedNormally)
        {
            try { failed = _fileSystemProvider.EnumerationFailures.ToArray(); }
            catch (Exception ex) { _logger.LogDebug(ex, "Could not read the provider's enumeration failures"); }
        }

        if (outcome == IndexingRunOutcome.Completed && failed.Count > 0)
            outcome = IndexingRunOutcome.CompletedWithGaps;

        if (failed.Count > 0)
            _logger.LogWarning("Indexing could not read {Count} location(s): {Locations}. The index lacks what was in them.",
                failed.Count, string.Join(", ", failed));

        _lastRun = new RunSummary(outcome, failed, duration, items);
        Interlocked.Increment(ref _indexingOperations);
    }

    // Set when the last indexing run's items lack real sizes and timestamps, so size and date
    // bounds cannot be answered. Such a query is refused rather than answered with an empty set.
    private volatile bool _fileMetadataUnavailable;
    private Task? _indexingTask;
    private Task? _monitoringTask;
    private Task? _fileChangeProcessingTask;
    private bool _disposed = false;

    // Enhanced performance counters with atomic operations
    // What the searches answered so far have measured: count, matches, and how long they took.
    private readonly SearchTimingTally _searchTiming = new();
    private long _totalIndexedFiles = 0;
    private readonly FullIndexNotice _fullIndexNotice = new();

    // Reported changes the processing task counted instead of applying, because the engine was being disposed.
    private volatile int _changesNotApplied;

    // The attributes of the directories above the changes the monitor reports, so a burst reads each once.
    private readonly DirectoryAttributeCache _directoryAttributes = new();

    // Changes taken from the monitor and not applied yet; past it the monitor waits.
    private const int MaxQueuedChanges = 16_384;

    // A directory the monitor reports without saying what is in it is read again.
    private readonly DirectoryReading _directoryReading;

    /// <summary>A directory reported while a pass ran, put back in line when the pass has ended. The report itself was already raised.</summary>
    private sealed class DirectoryAfterPass(string path) : FileChangeEventArgs(FileChangeType.Created, path);

    public WindowsSearchEngineImpl(
        IFileSystemProvider fileSystemProvider,
        ISearchIndex searchIndex,
        WindowsSearchEngineOptions options,
        ILogger<WindowsSearchEngineImpl> logger)
    {
        _fileSystemProvider = fileSystemProvider;
        _searchIndex = searchIndex;
        _options = options;
        _logger = logger;
        _directoryReading = new DirectoryReading(searchIndex, fileSystemProvider, _fullIndexNotice);

        // .NET 10: Channel for high-performance file change processing
        var channelOptions = new BoundedChannelOptions(MaxQueuedChanges)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false,
            AllowSynchronousContinuations = false
        };
        _fileChangeChannel = Channel.CreateBounded<FileChangeEventArgs>(channelOptions);
        _fileChangeWriter = _fileChangeChannel.Writer;
        _fileChangeReader = _fileChangeChannel.Reader;

        // .NET 10: Object pooling for better memory management
        _listPool = new SimpleObjectPool<List<FileItem>>(() => new List<FileItem>(), list => list.Clear());

        // Start file change processing task (tied to engine lifetime, not per-run CTS)
        _fileChangeProcessingTask = ProcessFileChangesAsync(_engineLifetimeCts.Token);

        _logger.LogInformation("WindowsSearchEngineImpl initialized with .NET 10 optimizations");
    }

    /// <inheritdoc/>
    public event EventHandler<IndexingProgressEventArgs>? IndexingProgressChanged;

    /// <inheritdoc/>
    public event EventHandler<FileChangeEventArgs>? FileChanged;

    /// <inheritdoc/>
    public event EventHandler<SearchProgressEventArgs>? SearchProgressChanged;

    /// <inheritdoc/>
    public bool IsIndexing => _indexingTask != null && !_indexingTask.IsCompleted;

    /// <inheritdoc/>
    public bool IsMonitoring => _monitoringTask != null && !_monitoringTask.IsCompleted;

    /// <inheritdoc/>
    public long TotalIndexedFiles => Interlocked.Read(ref _totalIndexedFiles);

    /// <inheritdoc/>
    public ISearchIndex? Index => _searchIndex;

    /// <inheritdoc/>
    public async Task StartIndexingAsync(IndexingOptions options, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();

        if (IsIndexing)
        {
            _logger.LogWarning("Indexing is already in progress, stopping current operation first");
            try
            {
                await StopIndexingAsync(CancellationToken.None).ConfigureAwait(false);
                await Task.Delay(250, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error stopping existing indexing operation");
            }
        }

        var validation = options.Validate();
        if (!validation.IsValid)
        {
            throw new ArgumentException(validation.ErrorMessage, nameof(options));
        }

        _currentIndexingOptions = options;
        _fullIndexNotice.Reset();
        _directoryAttributes.Clear();

        // A search that arrives before the index has anything to say is answered from the disk; tell
        // the index what it is being built with, so that answer follows the same rules.
        if (_searchIndex is WindowsSearchIndex windowsIndex)
            windowsIndex.Admission = options;
        _fileMetadataUnavailable = !_fileSystemProvider.ProvidesFileMetadata(options);

        // Create a fresh per-run CTS so Stop/Start cycles don't inherit a cancelled token
        CancellationTokenSource runCts;
        lock (_runLock)
        {
            _runCts?.Dispose();
            _runCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _engineLifetimeCts.Token);
            runCts = _runCts;
        }

        // Restart the file change processing task if it completed (e.g., after a previous stop)
        if (_fileChangeProcessingTask == null || _fileChangeProcessingTask.IsCompleted)
            _fileChangeProcessingTask = ProcessFileChangesAsync(_engineLifetimeCts.Token);

        // Indexing gets its own CTS, bounded by IndexingTimeout when one is set; monitoring gets a
        // separate one so that indexing completing or timing out does not cancel monitoring.
        var indexingCts = _options.IndexingTimeout is { } limit
            ? new CancellationTokenSource(limit)
            : new CancellationTokenSource();
        var combinedCts = CancellationTokenSource.CreateLinkedTokenSource(runCts.Token, indexingCts.Token);
        var monitoringCts = CancellationTokenSource.CreateLinkedTokenSource(runCts.Token);

        _directoryReading.BeginPass();
        _indexingTask = Task.Run(async () =>
        {
            try
            {
                await IndexingWorkerAsync(options, combinedCts.Token, indexingCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                _logger.LogDebug("Indexing operation was cancelled");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error in indexing worker");
            }
            finally
            {
                indexingCts.Dispose();
                combinedCts.Dispose();

                try
                {
                    foreach (var directory in _directoryReading.EndPass())
                        await _fileChangeWriter.WriteAsync(new DirectoryAfterPass(directory), _engineLifetimeCts.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is OperationCanceledException or ChannelClosedException or ObjectDisposedException)
                {
                    _logger.LogDebug("The engine is being disposed; directories reported during the pass are not read");
                }
            }
        }, CancellationToken.None); // always runs: a pass stopped before it began must still end as one, and release its sources

        if (_options.EnableRealtimeMonitoring && options.EnableMonitoring)
        {
            _monitoringTask = Task.Run(async () =>
            {
                try
                {
                    await MonitoringWorkerAsync(options, monitoringCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    _logger.LogDebug("Monitoring operation was cancelled");
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error in monitoring worker");
                }
                finally
                {
                    monitoringCts.Dispose();
                }
            }, monitoringCts.Token);
        }
        else
        {
            monitoringCts.Dispose();
        }

        _logger.LogInformation("Indexing started successfully with enhanced .NET 10 optimizations");
    }

    /// <inheritdoc/>
    public async Task StopIndexingAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();

        // Always cancel the current run CTS regardless of IsIndexing/IsMonitoring state
        lock (_runLock)
        {
            try { _runCts?.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        if (!IsIndexing && !IsMonitoring)
        {
            _logger.LogDebug("No indexing or monitoring operation is currently running");
            return;
        }

        _logger.LogInformation("Stopping indexing and monitoring operations...");

        // .NET 10: Enhanced task completion with timeout and graceful shutdown
        var stopTasks = new List<Task>();

        if (_indexingTask != null)
        {
            stopTasks.Add(WaitForTaskWithTimeoutAsync(_indexingTask, "indexing", TimeSpan.FromSeconds(30)));
        }

        if (_monitoringTask != null)
        {
            stopTasks.Add(WaitForTaskWithTimeoutAsync(_monitoringTask, "monitoring", TimeSpan.FromSeconds(10)));
        }

        try
        {
            await Task.WhenAll(stopTasks).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Some tasks did not stop cleanly");
        }

        _indexingTask = null;
        _monitoringTask = null;

        _logger.LogInformation("Indexing and monitoring stopped successfully");
    }

    /// <summary>
    /// .NET 10: Enhanced task timeout handling with better cancellation support
    /// </summary>
    private async Task WaitForTaskWithTimeoutAsync(Task task, string taskName, TimeSpan timeout)
    {
        try
        {
            using var timeoutCts = new CancellationTokenSource(timeout);
            await task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
            _logger.LogDebug("{TaskName} task completed successfully", taskName);
        }
        catch (OperationCanceledException) when (task.IsCompletedSuccessfully)
        {
            _logger.LogDebug("{TaskName} task completed successfully (was already done)", taskName);
        }
        catch (OperationCanceledException)
        {
            _logger.LogWarning("{TaskName} task did not complete within {Timeout} seconds", taskName, timeout.TotalSeconds);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error waiting for {TaskName} task to complete", taskName);
        }
    }

    /// <inheritdoc/>
    public async Task<SearchResult> SearchAsync(SearchQuery query, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();

        var validation = query.Validate();
        if (!validation.IsValid)
        {
            return SearchResult.Failed(query, TimeSpan.Zero, validation.ErrorMessage!);
        }

        if (_fileMetadataUnavailable && SearchQueryEvaluator.RequiresFileMetadata(query))
        {
            return SearchResult.Failed(query, TimeSpan.Zero,
                "This query filters on file size or dates, but the index was built without them: " +
                "the file system provider in use does not read sizes or timestamps unless " +
                "IndexingOptions.CollectFileMetadata is set. Re-index with it set to use these filters.");
        }

        var searchId = Guid.NewGuid().ToString("N")[..8];
        var stopwatch = Stopwatch.StartNew();

        _logger.LogDebug("🔍 Starting search {SearchId}: {SearchText}", searchId, query.SearchText);

        try
        {
            // Notify search started
            SearchProgressChanged?.Invoke(this, new SearchProgressEventArgs(
                query, 0, 0, TimeSpan.Zero, false, SearchPhase.Initializing));

            var totalMatches = 0L;

            // .NET 10: Use object pooling for better memory management
            var resultList = _listPool.Get();
            try
            {
                // .NET 10: Enhanced async enumeration with ConfigureAwait
                // SearchAsync now returns FastFileItem, convert to FileItem for internal storage
                // One match past MaxResults is asked for and counted, and not returned: it proves there is more.
                await foreach (var fastFileItem in _searchIndex.SearchAsync(ResultCap.Probe(query), cancellationToken).ConfigureAwait(false))
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    totalMatches++;
                    if (ResultCap.IsPastCap(query, totalMatches))
                        break;

                    resultList.Add(fastFileItem.ToFileItem());

                    // Update progress with adaptive frequency
                    if (totalMatches % GetProgressUpdateFrequency(totalMatches) == 0)
                    {
                        SearchProgressChanged?.Invoke(this, new SearchProgressEventArgs(
                            query, totalMatches, _searchIndex.Count, stopwatch.Elapsed, false, SearchPhase.SearchingIndex));
                    }

                }

                stopwatch.Stop();

                // Update statistics with atomic operations
                _searchTiming.Record(stopwatch.Elapsed, totalMatches);

                var searchTime = stopwatch.Elapsed;
                var hasMoreResults = ResultCap.IsPastCap(query, totalMatches);

                // .NET 10: Enhanced metrics collection
                var metrics = new SearchMetrics
                {
                    FilesProcessed = _searchIndex.Count,
                    FilesFiltered = totalMatches,
                    TextMatchingTime = searchTime,
                    MemoryUsage = _searchIndex.MemoryUsage,
                    UsedIndex = true,
                    IndexHitRate = 100.0
                };

                // .NET 10: Create a copy of resultList before returning to pool
                // This is necessary because ConvertToFastFileItemAsyncEnumerable uses lazy evaluation
                // and the enumeration may happen after the finally block clears the list
                var resultListCopy = resultList.ToList();

                var result = SearchResult.Success(
                    query, totalMatches, resultListCopy.Count, searchTime,
                    ConvertToFastFileItemAsyncEnumerable(resultListCopy), metrics, hasMoreResults);

                // Notify search completed
                SearchProgressChanged?.Invoke(this, new SearchProgressEventArgs(
                    query, totalMatches, _searchIndex.Count, searchTime, true, SearchPhase.Completed));

                _logger.LogDebug("🔍 Search {SearchId} completed: {Matches} matches in {ElapsedMs}ms",
                    searchId, totalMatches, searchTime.TotalMilliseconds);

                return result;
            }
            finally
            {
                // Return the list to the pool
                resultList.Clear();
                _listPool.Return(resultList);
            }
        }
        catch (OperationCanceledException)
        {
            stopwatch.Stop();

            SearchProgressChanged?.Invoke(this, new SearchProgressEventArgs(
                query, 0, 0, stopwatch.Elapsed, true, SearchPhase.Cancelled));

            _logger.LogDebug("🔍 Search {SearchId} cancelled after {ElapsedMs}ms", searchId, stopwatch.ElapsedMilliseconds);

            return SearchResult.Empty(query, stopwatch.Elapsed, "Search was cancelled");
        }
        catch (Exception ex)
        {
            stopwatch.Stop();

            SearchProgressChanged?.Invoke(this, new SearchProgressEventArgs(
                query, 0, 0, stopwatch.Elapsed, true, SearchPhase.Failed));

            _logger.LogError(ex, "🔍 Search {SearchId} failed: {Error}", searchId, ex.Message);

            return SearchResult.Failed(query, stopwatch.Elapsed, ex.Message);
        }
    }

    /// <summary>
    /// .NET 10: Adaptive progress update frequency based on result count
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int GetProgressUpdateFrequency(long totalMatches) => totalMatches switch
    {
        < 1000 => 50,      // Update every 50 matches for small results
        < 10000 => 100,    // Update every 100 matches for medium results  
        < 100000 => 500,   // Update every 500 matches for large results
        _ => 1000          // Update every 1000 matches for very large results
    };

    /// <inheritdoc/>
    public async Task<SearchResult> SearchAsync(string searchText, CancellationToken cancellationToken = default)
    {
        var query = new SearchQuery { SearchText = searchText };
        return await SearchAsync(query, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async IAsyncEnumerable<SearchResult> SearchRealTimeAsync(
        SearchQuery query,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();

        var lastQuery = string.Empty;
        var debounceDelay = TimeSpan.FromMilliseconds(_options.UseAdvancedStringOptimizations ? 150 : 200);
        var lastSearchTime = DateTime.MinValue;

        while (!cancellationToken.IsCancellationRequested)
        {
            var currentTime = DateTime.Now;
            var timeSinceLastSearch = currentTime - lastSearchTime;

            // .NET 10: Enhanced debouncing with string optimization awareness
            if (query.SearchText != lastQuery && timeSinceLastSearch >= debounceDelay)
            {
                lastQuery = query.SearchText;
                lastSearchTime = currentTime;

                var result = await SearchAsync(query, cancellationToken).ConfigureAwait(false);
                yield return result;
            }

            // .NET 10: Adaptive delay based on system performance
            var delayMs = 50; // Simplified without complex CPU monitoring
            await Task.Delay(delayMs, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <inheritdoc/>
    public async Task<IndexingStatistics> GetIndexingStatisticsAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        var indexStats = await _searchIndex.GetStatisticsAsync(cancellationToken).ConfigureAwait(false);

        var run = _lastRun;

        // Convert IndexStatistics to IndexingStatistics
        return new IndexingStatistics
        {
            TotalFiles = indexStats.TotalFiles,
            TotalDirectories = indexStats.TotalDirectories,
            IndexMemoryUsage = indexStats.MemoryUsageBytes,
            LastUpdateTime = indexStats.LastUpdated ?? DateTime.MinValue,
            LastRunOutcome = run?.Outcome ?? IndexingRunOutcome.None,
            FailedLocations = run?.FailedLocations ?? Array.Empty<string>(),
            LastIndexingTime = run?.Duration ?? TimeSpan.Zero,
            AverageIndexingSpeed = run is { Duration.TotalSeconds: > 0 } ? run.Items / run.Duration.TotalSeconds : 0,
            IndexingOperations = Interlocked.Read(ref _indexingOperations),
        };
    }

    /// <inheritdoc/>
    public async Task<SearchStatistics> GetSearchStatisticsAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();

        return await Task.Run(() =>
        {
            var timing = _searchTiming.Read();
            var scans = _searchIndex is WindowsSearchIndex windowsIndex ? windowsIndex.FilesystemScans : 0;

            return new SearchStatistics
            {
                TotalSearches = timing.Searches,
                TotalMatches = timing.Matches,
                AverageSearchTime = timing.Average,
                FastestSearchTime = timing.Fastest,
                SlowestSearchTime = timing.Slowest,
                TotalSearchTime = timing.Total,
                // Which searches the file system also answered is the index's knowledge: it counts the scans it ran.
                // A search it scanned for is not an index hit.
                IndexHits = Math.Max(0, timing.Searches - scans),
                FileSystemScans = scans,
                LastSearch = timing.LastSearchUtc
            };
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task ClearCacheAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();

        await _searchIndex.ClearAsync(cancellationToken).ConfigureAwait(false);

        _searchTiming.Reset();
        Interlocked.Exchange(ref _totalIndexedFiles, 0);

        _searchStats.Clear();

        // .NET 10: Force garbage collection for better memory management
        if (_options.UseAggressiveMemoryOptimization)
        {
            GC.Collect(2, GCCollectionMode.Aggressive, true, true);
        }

        _logger.LogInformation("🧹 Cache and statistics cleared");
    }

    /// <inheritdoc/>
    public async Task<int> SaveIndexAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();

        var persistence = RequirePersistence();

        var savedCount = await _searchIndex.SaveToPersistenceAsync(cancellationToken).ConfigureAwait(false);
        _logger.LogInformation("Index saved to {Store}: {SavedCount} items", persistence.StoragePath, savedCount);

        return savedCount;
    }

    /// <inheritdoc/>
    public async Task<int> LoadIndexAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();

        var persistence = RequirePersistence();

        var loadedCount = await _searchIndex.LoadFromPersistenceAsync(cancellationToken).ConfigureAwait(false);

        // Update indexed files count
        var stats = await _searchIndex.GetStatisticsAsync(cancellationToken).ConfigureAwait(false);
        Interlocked.Exchange(ref _totalIndexedFiles, stats.TotalFiles);

        _logger.LogInformation("Index loaded from {Store}: {LoadedCount} items", persistence.StoragePath, loadedCount);

        return loadedCount;
    }

    /// <summary>
    /// Returns the store this engine's index writes to, or throws saying how to give it one.
    /// </summary>
    /// <remarks>
    /// This used to log a warning and return successfully, which meant a caller who never composed
    /// the engine with a store believed their index had been saved.
    /// </remarks>
    private IIndexPersistence RequirePersistence()
    {
        return _searchIndex.Persistence ?? throw new InvalidOperationException(
            "This engine has no persistence store, so there is nothing to save to or load from. " +
            "Create it with FastFinder.CreateSearchEngine(persistence) to give it one.");
    }

    /// <inheritdoc/>
    public async Task OptimizeIndexAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();

        await _searchIndex.OptimizeAsync(cancellationToken).ConfigureAwait(false);

        // Memory optimization after index optimization. The string pool is deliberately not
        // touched here: the index holds pool ids for every entry, so evicting pooled strings
        // would make those entries report empty paths and names. LazyFormatCache holds only
        // recomputable values keyed by content, so trimming it is safe.
        if (_options.UseAggressiveMemoryOptimization)
        {
            LazyFormatCache.Cleanup();
            GC.Collect();
        }

        _logger.LogInformation("⚡ Index optimization completed");
    }

    /// <inheritdoc/>
    public async Task RefreshIndexAsync(IEnumerable<string>? locations = null, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();

        if (_currentIndexingOptions == null)
        {
            _logger.LogWarning("Cannot refresh index: no previous indexing options available");
            return;
        }

        var refreshOptions = _currentIndexingOptions;

        if (locations != null)
        {
            refreshOptions = new IndexingOptions
            {
                SpecificDirectories = locations.ToList(),
                ExcludedPaths = _currentIndexingOptions.ExcludedPaths,
                ExcludedExtensions = _currentIndexingOptions.ExcludedExtensions,
                IncludeHidden = _currentIndexingOptions.IncludeHidden,
                IncludeSystem = _currentIndexingOptions.IncludeSystem,
                MaxFileSize = _currentIndexingOptions.MaxFileSize,
                MaxDepth = _currentIndexingOptions.MaxDepth,
                FollowSymlinks = _currentIndexingOptions.FollowSymlinks,
                CollectFileMetadata = _currentIndexingOptions.CollectFileMetadata,
                ParallelThreads = _currentIndexingOptions.ParallelThreads,
                BatchSize = _currentIndexingOptions.BatchSize
            };
        }

        await StartIndexingAsync(refreshOptions, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// .NET 10: Enhanced indexing worker with advanced parallel processing
    /// </summary>
    private async Task IndexingWorkerAsync(IndexingOptions options, CancellationToken cancellationToken, CancellationToken timeoutToken)
    {
        var stopwatch = Stopwatch.StartNew();
        var processedFiles = 0L;
        var batchSize = Math.Min(options.BatchSize, _options.MaxConcurrentOperations * 50);
        var capReached = false;

        // .NET 10: Use object pooling for batch processing
        var batch = _listPool.Get();

        try
        {
            _logger.LogInformation("Starting enhanced indexing with {Threads} threads", options.ParallelThreads);

            var locations = options.GetEffectiveSearchLocations();

            IndexingProgressChanged?.Invoke(this, new IndexingProgressEventArgs(
                string.Join(", ", locations), 0, 0, TimeSpan.Zero, string.Empty, IndexingPhase.Initializing));

            // .NET 10: Enhanced async enumeration with ConfigureAwait
            await foreach (var fileItem in _fileSystemProvider.EnumerateFilesAsync(locations, options, cancellationToken).ConfigureAwait(false))
            {
                cancellationToken.ThrowIfCancellationRequested();

                batch.Add(fileItem);
                processedFiles++;

                if (options.MaxFileCount.HasValue && processedFiles >= options.MaxFileCount.Value)
                {
                    capReached = true;
                    break;
                }

                // Process in adaptive batches for better performance
                if (batch.Count >= batchSize)
                {
                    // Convert FileItem to FastFileItem for the new interface
                    await _searchIndex.AddBatchAsync(batch.Select(f => f.ToFastFileItem()), cancellationToken).ConfigureAwait(false);
                    batch.Clear();

                    // Update total indexed files atomically
                    Interlocked.Exchange(ref _totalIndexedFiles, processedFiles);

                    // Report progress with adaptive frequency
                    if (processedFiles % GetProgressReportFrequency(processedFiles) == 0)
                    {
                        IndexingProgressChanged?.Invoke(this, new IndexingProgressEventArgs(
                            string.Join(", ", locations), processedFiles, -1, stopwatch.Elapsed,
                            fileItem.FullPath, IndexingPhase.Indexing));
                    }
                }

                // .NET 10: Adaptive yielding based on performance
                if (processedFiles % 100 == 0)
                    await Task.Yield();
            }

            // Process remaining files
            if (batch.Count > 0)
            {
                // Convert FileItem to FastFileItem for the new interface
                await _searchIndex.AddBatchAsync(batch.Select(f => f.ToFastFileItem()), cancellationToken).ConfigureAwait(false);
                Interlocked.Exchange(ref _totalIndexedFiles, processedFiles);
            }

            // A provider that sees cancellation ends its enumeration quietly; that is a pass that was stopped,
            // not one that read everything.
            if (!capReached)
                cancellationToken.ThrowIfCancellationRequested();

            stopwatch.Stop();

            RecordRun(
                capReached ? IndexingRunOutcome.CapReached : IndexingRunOutcome.Completed,
                processedFiles, stopwatch.Elapsed, completedNormally: true);

            if (capReached)
            {
                _logger.LogWarning(
                    "Indexing cap reached: {ProcessedFiles} files indexed (MaxFileCount={MaxFileCount}). Files beyond the cap are not indexed.",
                    processedFiles, options.MaxFileCount);

                IndexingProgressChanged?.Invoke(this, new IndexingProgressEventArgs(
                    string.Join(", ", locations), processedFiles, processedFiles, stopwatch.Elapsed,
                    "CapReached", IndexingPhase.CapReached));
            }
            else
            {
                _logger.LogInformation("Enhanced indexing completed: {ProcessedFiles} files in {ElapsedMs}ms",
                    processedFiles, stopwatch.ElapsedMilliseconds);

                IndexingProgressChanged?.Invoke(this, new IndexingProgressEventArgs(
                    string.Join(", ", locations), processedFiles, processedFiles, stopwatch.Elapsed,
                    "Completed", IndexingPhase.Completed));
            }
        }
        catch (OperationCanceledException) when (timeoutToken.IsCancellationRequested)
        {
            // Cut short by IndexingTimeout, not by the caller: the index is incomplete and nothing
            // else would say so. Items indexed so far remain searchable.
            if (batch.Count > 0)
            {
                await _searchIndex.AddBatchAsync(batch.Select(f => f.ToFastFileItem()), CancellationToken.None).ConfigureAwait(false);
                Interlocked.Exchange(ref _totalIndexedFiles, processedFiles);
            }

            var message =
                $"Indexing timed out after {_options.IndexingTimeout} with {processedFiles} items indexed; " +
                "the index is incomplete. Raise or remove WindowsSearchEngineOptions.IndexingTimeout.";
            _logger.LogWarning("{Message}", message);

            RecordRun(IndexingRunOutcome.TimedOut, processedFiles, stopwatch.Elapsed, completedNormally: false);

            IndexingProgressChanged?.Invoke(this, new IndexingProgressEventArgs(
                "Timeout", processedFiles, processedFiles, stopwatch.Elapsed,
                message, IndexingPhase.Failed));
        }
        catch (OperationCanceledException)
        {
            _logger.LogDebug("Indexing stopped: {ProcessedFiles} files processed (cancellation requested)", processedFiles);

            RecordRun(IndexingRunOutcome.Cancelled, processedFiles, stopwatch.Elapsed, completedNormally: false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Indexing failed after processing {ProcessedFiles} files", processedFiles);

            RecordRun(IndexingRunOutcome.Failed, processedFiles, stopwatch.Elapsed, completedNormally: false);

            IndexingProgressChanged?.Invoke(this, new IndexingProgressEventArgs(
                "Error", processedFiles, processedFiles, stopwatch.Elapsed,
                ex.Message, IndexingPhase.Failed));
        }
        finally
        {
            // Return the batch list to the pool
            batch.Clear();
            _listPool.Return(batch);
        }
    }

    /// <summary>
    /// .NET 10: Adaptive progress reporting frequency
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int GetProgressReportFrequency(long processedFiles) => processedFiles switch
    {
        < 10000 => 100,    // Every 100 files for small operations
        < 100000 => 500,   // Every 500 files for medium operations
        < 1000000 => 1000, // Every 1000 files for large operations
        _ => 5000          // Every 5000 files for very large operations
    };

    /// <summary>
    /// .NET 10: Channel-based file change processing for better performance
    /// </summary>
    private async Task ProcessFileChangesAsync(CancellationToken cancellationToken)
    {
        await foreach (var change in _fileChangeReader.ReadAllAsync(CancellationToken.None).ConfigureAwait(false))
        {
            // The engine is being disposed: what is still queued is counted, and said once by Dispose.
            if (cancellationToken.IsCancellationRequested)
            {
                _changesNotApplied++;
                continue;
            }

            await ApplyChangeAsync(change, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task ApplyChangeAsync(FileChangeEventArgs change, CancellationToken cancellationToken)
    {
        try
        {
            if (change is DirectoryToCompare)
            {
                // Changes the monitor lost: each is applied and raised as if it had been reported now.
                foreach (var unreported in await CompareDirectoryAsync(change.NewPath, cancellationToken).ConfigureAwait(false))
                    await ApplyChangeAsync(unreported, cancellationToken).ConfigureAwait(false);
                return;
            }

            await ProcessFileChangeAsync(change, cancellationToken).ConfigureAwait(false);
            if (change is not DirectoryAfterPass)
                FileChanged?.Invoke(this, change);
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            _changesNotApplied++;
        }
        catch (Exception ex)
        {
            // Warning, not Debug: the change is dropped and the index no longer follows the file system
            // for this path, which a consumer at its default log level could not otherwise see.
            _logger.LogWarning(ex, "A {ChangeType} change was dropped, the index may disagree with the file system for {Path}",
                change.ChangeType, change.NewPath);
        }
    }

    private async Task<IReadOnlyList<FileChangeEventArgs>> CompareDirectoryAsync(string path, CancellationToken cancellationToken)
    {
        if (_currentIndexingOptions is not { } options
            || await _fileSystemProvider.GetFileInfoAsync(path, cancellationToken).ConfigureAwait(false) is not { IsDirectory: true } directory)
            return [];

        return await _directoryReading.CompareAsync(
            directory, options, await IsBeneathSkippedAsync(path, options, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>A pass does not enter a hidden directory below its location, so nothing beneath one belongs to what it indexed.</summary>
    private Task<bool> IsBeneathSkippedAsync(string path, IndexingOptions options, CancellationToken cancellationToken) =>
        IndexingAdmission.IsBeneathSkippedDirectoryAsync(
            path, options.GetEffectiveSearchLocations(), options,
            (directory, ct) => _fileSystemProvider.GetAttributesAsync(directory, ct),
            cancellationToken, _directoryAttributes);

    /// <summary>
    /// .NET 10: Enhanced monitoring worker with channel-based communication
    /// </summary>
    private async Task MonitoringWorkerAsync(IndexingOptions options, CancellationToken cancellationToken)
    {
        try
        {
            var monitoringOptions = new MonitoringOptions
            {
                IncludeSubdirectories = true,
                BufferSize = _options.FileWatcherBufferSize,
                DebounceInterval = TimeSpan.FromMilliseconds(500),
                ExcludedPaths = options.ExcludedPaths.ToList()
            };

            var locations = options.GetEffectiveSearchLocations();

            _logger.LogInformation("Starting enhanced file system monitoring for: {Locations}", string.Join(", ", locations));

            var sweep = new LostChangeSweep(
                _searchIndex, (directory, ct) => _fileChangeWriter.WriteAsync(directory, ct).AsTask(), () => _directoryReading.PassRunning, _logger);

            // .NET 10: Channel-based change processing for better throughput
            await foreach (var change in _fileSystemProvider.MonitorChangesAsync(locations, monitoringOptions, cancellationToken).ConfigureAwait(false))
            {
                if (change is LostChanges lost)
                {
                    sweep.Report(lost, cancellationToken);
                    continue;
                }

                // Write to channel for asynchronous processing
                if (!_fileChangeWriter.TryWrite(change))
                {
                    // Channel is full, wait for space
                    await _fileChangeWriter.WriteAsync(change, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            _logger.LogDebug("File system monitoring cancelled");
        }
        catch (ChannelClosedException)
        {
            // Channel is closed during engine disposal — treat as normal shutdown
            _logger.LogDebug("File change channel closed, monitoring stopping");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Enhanced file system monitoring failed");
        }
        // Note: do NOT complete the channel here — the channel outlives individual monitoring
        // runs and must remain open for subsequent StartIndexingAsync calls. Only Dispose()
        // completes the channel.
    }

    private async Task ProcessFileChangeAsync(FileChangeEventArgs change, CancellationToken cancellationToken)
    {
        // What the monitor says about a path overrides what was remembered of it (a directory made hidden, removed, renamed).
        _directoryAttributes.Invalidate(change.NewPath);
        _directoryAttributes.Invalidate(change.OldPath);

        switch (change.ChangeType)
        {
            case FileChangeType.Created:
            case FileChangeType.Modified:
                var fileItem = await _fileSystemProvider.GetFileInfoAsync(change.NewPath, cancellationToken).ConfigureAwait(false);
                if (fileItem != null)
                {
                    // Created says nothing of what a directory holds: it may have been moved here with its contents, or
                    // stand for one that was removed and made again.
                    await IndexIfAdmittedAsync(
                        fileItem, change.Timestamp, readDirectory: change.ChangeType == FileChangeType.Created, cancellationToken).ConfigureAwait(false);
                }
                else if (change.ChangeType == FileChangeType.Created)
                {
                    _directoryReading.Missed(change.NewPath);
                }
                break;

            // A directory's deletion or rename arrives as one event for the directory; the tree
            // operations carry it to everything indexed beneath it.
            case FileChangeType.Deleted:
                _directoryReading.Forget(change.NewPath);
                await _searchIndex.RemoveTreeAsync(change.NewPath, cancellationToken).ConfigureAwait(false);
                break;

            case FileChangeType.Renamed:
                // A move carries what the index holds of the old path. When that is not the whole picture, or the pair is
                // not a move, what the directory brought with it is not in the index yet.
                var renamedFileItem = await _fileSystemProvider.GetFileInfoAsync(change.NewPath, cancellationToken).ConfigureAwait(false);
                var carried = await _directoryReading.CarriesAsync(
                    change.OldPath, renamedFileItem?.IsDirectory, change.Timestamp, cancellationToken).ConfigureAwait(false);
                _directoryReading.Forget(change.OldPath);
                _directoryReading.Forget(change.NewPath);
                if (!string.IsNullOrEmpty(change.OldPath))
                {
                    // A pair whose new path is beneath its old one is not a move (a directory cannot move
                    // into itself); applying it would re-root every descendant once more per event.
                    var applied = await _searchIndex.ApplyRenameAsync(
                        change.OldPath, change.NewPath, _fileSystemProvider.ExistsAsync, cancellationToken).ConfigureAwait(false);
                    carried &= applied;
                    if (!applied)
                    {
                        _logger.LogWarning(
                            "A reported rename is not a move ('{OldPath}' → '{NewPath}'); the index follows the file system instead",
                            change.OldPath, change.NewPath);
                    }
                }
                if (renamedFileItem != null)
                {
                    await IndexIfAdmittedAsync(renamedFileItem, change.Timestamp, readDirectory: !carried, cancellationToken).ConfigureAwait(false);
                }
                else if (!carried)
                {
                    _directoryReading.Missed(change.NewPath);
                }
                break;
        }

        // The statistic describes the index, which monitoring changes after the pass is over.
        var count = _searchIndex.Count;
        Interlocked.Exchange(ref _totalIndexedFiles, count);
        _fullIndexNotice.Observe(count, _currentIndexingOptions?.MaxFileCount);
    }

    /// <summary>
    /// Puts an item a monitor reported into the index if the indexing pass would have admitted it
    /// (<see cref="IndexingAdmission.IndexMonitoredAsync"/>), and says once when the cap refuses it.
    /// </summary>
    /// <param name="item">The item as the file system describes it.</param>
    /// <param name="reported">When the monitor reported it.</param>
    /// <param name="readDirectory">Whether a directory's contents are read as well (<see cref="DirectoryReading"/>).</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    private async Task IndexIfAdmittedAsync(FileItem item, DateTime reported, bool readDirectory, CancellationToken cancellationToken)
    {
        var options = _currentIndexingOptions;
        if (options is null)
        {
            await _searchIndex.UpdateAsync(item.ToFastFileItem(), cancellationToken).ConfigureAwait(false);
            return;
        }

        var beneathSkipped = await IsBeneathSkippedAsync(item.FullPath, options, cancellationToken).ConfigureAwait(false);

        var outcome = await IndexingAdmission.IndexMonitoredAsync(
            _searchIndex, item, options, cancellationToken, beneathSkippedDirectory: beneathSkipped).ConfigureAwait(false);
        if (outcome == MonitoredOutcome.CapReached)
        {
            if (_fullIndexNotice.FirstRefusal())
            {
                _logger.LogWarning(
                    "The index holds MaxFileCount ({MaxFileCount}) items; files created after the pass are not added until some are removed.",
                    options.MaxFileCount);
            }

            _logger.LogDebug("Not added, the index is full: {Path}", item.FullPath);
        }

        if (readDirectory && item.IsDirectory)
        {
            var read = await _directoryReading.ReadAsync(item, reported, options, beneathSkipped, cancellationToken).ConfigureAwait(false);
            if (read.CapReached)
            {
                _logger.LogWarning(
                    "The index holds MaxFileCount ({MaxFileCount}) items; files created after the pass are not added until some are removed.",
                    options.MaxFileCount);
            }
        }
    }

    /// <summary>
    /// .NET 10: Enhanced async enumerable conversion with object pooling
    /// </summary>
    private static async IAsyncEnumerable<FileItem> ConvertToAsyncEnumerable(IList<FileItem> items)
    {
        await Task.Yield();
        foreach (var item in items)
        {
            yield return item;
        }
    }

    /// <summary>
    /// Convert FileItem list to FastFileItem async enumerable
    /// </summary>
    private static async IAsyncEnumerable<FastFileItem> ConvertToFastFileItemAsyncEnumerable(IList<FileItem> items)
    {
        await Task.Yield();
        foreach (var item in items)
        {
            yield return item.ToFastFileItem();
        }
    }

    private static string GetDefaultIndexPath()
    {
        var appDataPath = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var fastFindPath = Path.Combine(appDataPath, "FastFind.NET");
        Directory.CreateDirectory(fastFindPath);
        return Path.Combine(fastFindPath, "index.dat");
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ThrowIfDisposed()
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(WindowsSearchEngineImpl));
    }

    /// <summary>Whether the index holds its entries somewhere that stays when the engine is gone.</summary>
    private bool IndexOutlivesEngine => _searchIndex is not WindowsSearchIndex { Persistence: null };

    /// <summary>Waits, at most <paramref name="limit"/>, until every queued change has been applied.</summary>
    private void DrainFileChanges(TimeSpan limit)
    {
        try
        {
            _fileChangeProcessingTask?.Wait(limit);
        }
        catch (AggregateException ex)
        {
            _logger.LogWarning(ex, "Applying the queued changes failed");
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;

        // The processing task ends when the queue is empty and nothing can be added to it.
        _fileChangeWriter.TryComplete();

        // An index that outlives this engine keeps what is queued now; one in memory goes with it, and nothing is waited for.
        if (IndexOutlivesEngine)
            DrainFileChanges(TimeSpan.FromSeconds(2));

        // Whatever is still queued is counted instead of applied.
        try { _engineLifetimeCts.Cancel(); }
        catch (ObjectDisposedException) { }

        // Cancel the current run to stop indexing/monitoring tasks
        lock (_runLock)
        {
            try { _runCts?.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        // .NET 10: Enhanced disposal with better timeout handling
        var waitTasks = new List<Task>();

        if (_indexingTask != null && !_indexingTask.IsCompleted)
            waitTasks.Add(_indexingTask);

        if (_monitoringTask != null && !_monitoringTask.IsCompleted)
            waitTasks.Add(_monitoringTask);

        if (_fileChangeProcessingTask != null && !_fileChangeProcessingTask.IsCompleted)
            waitTasks.Add(_fileChangeProcessingTask);

        if (waitTasks.Count > 0)
        {
            try
            {
                Task.WaitAll(waitTasks.ToArray(), TimeSpan.FromSeconds(2));
            }
            catch (AggregateException ex)
            {
                foreach (var innerEx in ex.InnerExceptions)
                {
                    if (innerEx is not OperationCanceledException)
                    {
                        _logger.LogWarning(innerEx, "Exception during disposal cleanup");
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Exception during disposal cleanup");
            }
        }

        if (_changesNotApplied > 0 && IndexOutlivesEngine)
        {
            _logger.LogWarning(
                "{Count} reported changes were not applied before the engine was disposed; the index may disagree with the file system until the next pass.",
                _changesNotApplied);
        }

        // Dispose resources
        try
        {
            _engineLifetimeCts.Dispose();
            lock (_runLock)
            {
                _runCts?.Dispose();
                _runCts = null;
            }
            _fileSystemProvider.Dispose();
            _searchIndex.Dispose();
            _listPool.Dispose();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error disposing resources");
        }
    }
}

/// <summary>
/// .NET 10: Simple object pool implementation for high performance
/// </summary>
internal class SimpleObjectPool<T> : IDisposable where T : class
{
    private readonly Func<T> _factory;
    private readonly Action<T> _reset;
    private readonly ConcurrentQueue<T> _objects = new();
    private readonly int _maxObjects = Environment.ProcessorCount * 4;

    public SimpleObjectPool(Func<T> factory, Action<T> reset)
    {
        _factory = factory;
        _reset = reset;
    }

    public T Get()
    {
        return _objects.TryDequeue(out var obj) ? obj : _factory();
    }

    public void Return(T obj)
    {
        if (_objects.Count < _maxObjects)
        {
            _reset(obj);
            _objects.Enqueue(obj);
        }
    }

    public void Dispose()
    {
        while (_objects.TryDequeue(out var obj))
        {
            if (obj is IDisposable disposable)
                disposable.Dispose();
        }
    }
}