using System.Collections.Concurrent;
using FastFind.Interfaces;
using FastFind.Models;
using Microsoft.Extensions.Logging;

namespace FastFind.Indexing;

/// <summary>
/// Said by a monitor when changes beneath a location were made and not reported: its buffer overflowed, or they were dropped
/// because nobody took them in time. It names no change, so an engine does not raise it as one.
/// </summary>
/// <param name="location">The monitored location.</param>
/// <param name="sinceUtc">The changes before this moment were reported.</param>
internal sealed class LostChanges(string location, DateTime sinceUtc) : FileChangeEventArgs(FileChangeType.Modified, location)
{
    public DateTime SinceUtc { get; } = sinceUtc;
}

/// <summary>A directory whose own entries are to be compared with the index (<see cref="DirectoryReading.CompareAsync"/>).</summary>
internal sealed class DirectoryToCompare(string path) : FileChangeEventArgs(FileChangeType.Modified, path);

/// <summary>
/// What a monitor remembers to be able to say since when it has lost changes. An overflow is told after the fact and without a
/// time; what it lost was made after the last change that did arrive.
/// </summary>
internal sealed class ChangeLoss
{
    /// <summary>
    /// Added to the front of the window: a batch is lost while the one before it is still being handed out, and a file
    /// system may stamp a directory a moment before it reports the change.
    /// </summary>
    internal static readonly TimeSpan Margin = TimeSpan.FromSeconds(10);

    private readonly ConcurrentDictionary<string, long> _lastSeen = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTime> _lost = new(StringComparer.Ordinal);
    private volatile bool _any;

    /// <summary>The watch of <paramref name="location"/> begins, or a change beneath it arrived.</summary>
    public void Seen(string location) => _lastSeen[location] = DateTime.UtcNow.Ticks;

    /// <summary>The watch of <paramref name="location"/> reported an error: changes since the last one that arrived may be missing.</summary>
    public void Lost(string location) =>
        Add(location, _lastSeen.TryGetValue(location, out var ticks) ? new DateTime(ticks, DateTimeKind.Utc) : DateTime.UtcNow);

    /// <summary>A change that arrived at <paramref name="arrived"/> was dropped. Which location it was in does not matter.</summary>
    public void Dropped(DateTime arrived)
    {
        foreach (var location in _lastSeen.Keys) Add(location, arrived.ToUniversalTime());
    }

    /// <summary>What was lost since the last call.</summary>
    public IReadOnlyList<LostChanges> Take()
    {
        if (!_any) return [];
        lock (_lost)
        {
            var taken = _lost.Select(l => new LostChanges(l.Key, l.Value)).ToArray();
            _lost.Clear();
            _any = false;
            return taken;
        }
    }

    private void Add(string location, DateTime sinceUtc)
    {
        sinceUtc -= Margin;
        lock (_lost)
        {
            if (!_lost.TryGetValue(location, out var earlier) || sinceUtc < earlier) _lost[location] = sinceUtc;
            _any = true;
        }
    }
}

/// <summary>
/// Finds the directories in which changes were made that a monitor did not report, without listing the location again.
/// </summary>
/// <remarks>
/// <para>
/// A file system changes a directory's last-write time when an entry in it is created, removed or renamed. So only the
/// directories the index holds are looked at, one read of the time each, and those written since the loss began are handed to
/// the engine to be compared. A directory made meanwhile is found by the comparison of the one that holds it.
/// </para>
/// <para>
/// Not found this way: a file that was only written to (its size and time in the index stay old until its next change),
/// anything on a file system that does not keep a directory's last-write time (FAT, exFAT), and entries in a directory
/// whose time was set back afterwards.
/// </para>
/// <para>
/// A busy drive overflows again and again. Losses are gathered until <paramref name="settle"/> has passed, and after a
/// sweep there is a rest in proportion to what it cost (<see cref="RestPerSweep"/>), so sweeping takes at most a small
/// share of the time however often changes are lost.
/// </para>
/// </remarks>
/// <param name="index">The index to repair.</param>
/// <param name="submit">Puts a <see cref="DirectoryToCompare"/> in line with the changes the monitor reports.</param>
/// <param name="passRunning">Whether an indexing pass is running; a sweep waits for its end.</param>
/// <param name="logger">Says what a sweep found.</param>
/// <param name="settle">How long losses are gathered.</param>
/// <param name="lastWriteUtc">Reads a directory's last-write time; the file system's by default.</param>
internal sealed class LostChangeSweep(
    ISearchIndex index,
    Func<DirectoryToCompare, CancellationToken, Task> submit,
    Func<bool> passRunning,
    ILogger logger,
    TimeSpan? settle = null,
    Func<string, DateTime>? lastWriteUtc = null)
{
    /// <summary>The rest after a sweep, as a multiple of how long it took.</summary>
    internal const int RestPerSweep = 20;

    private readonly TimeSpan _settle = settle ?? TimeSpan.FromSeconds(2);
    private readonly Func<string, DateTime> _lastWriteUtc = lastWriteUtc ?? Directory.GetLastWriteTimeUtc;
    private readonly Dictionary<string, DateTime> _pending = new(StringComparer.Ordinal);
    private bool _running;
    private DateTime _restUntil;

    /// <summary>Changes were lost; the sweep runs by itself, once for all that is reported before it begins.</summary>
    public void Report(LostChanges lost, CancellationToken cancellationToken)
    {
        lock (_pending)
        {
            if (!_pending.TryGetValue(lost.NewPath, out var earlier) || lost.SinceUtc < earlier)
                _pending[lost.NewPath] = lost.SinceUtc;
            if (_running) return;
            _running = true;
        }

        _ = Task.Run(() => RunAsync(cancellationToken), CancellationToken.None);
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            KeyValuePair<string, DateTime>[] taken = [];
            try
            {
                await Task.Delay(_settle, cancellationToken).ConfigureAwait(false);
                while (passRunning() || DateTime.UtcNow < _restUntil)
                    await Task.Delay(_settle, cancellationToken).ConfigureAwait(false);

                lock (_pending)
                {
                    taken = _pending.ToArray();
                    _pending.Clear();
                }

                foreach (var (location, sinceUtc) in taken)
                    await SweepAsync(location, sinceUtc, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception) when (cancellationToken.IsCancellationRequested)
            {
                lock (_pending) { _running = false; }
                return; // monitoring has ended; the next pass reads everything
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Looking for changes that were not reported failed; the index may disagree with the file system");
            }

            lock (_pending)
            {
                if (_pending.Count > 0) continue;
                _running = false;
                return;
            }
        }
    }

    internal async Task SweepAsync(string location, DateTime sinceUtc, CancellationToken cancellationToken)
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();

        // Taken first and looked at after: a store-backed index holds a connection while it is read.
        var directories = new List<string> { location };
        await foreach (var item in index.GetByDirectoryAsync(location, recursive: true, cancellationToken).ConfigureAwait(false))
        {
            if (item.IsDirectory) directories.Add(item.FullPath);
        }

        var written = new List<string>();
        foreach (var directory in directories)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                // A directory that is gone answers with a time long past; the one that held it was written.
                if (_lastWriteUtc(directory) >= sinceUtc) written.Add(directory);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogDebug(ex, "Could not read the last-write time of {Directory}", directory);
            }
        }

        // Only the looking is counted: handing over waits for the changes in line before it.
        var took = System.Diagnostics.Stopwatch.GetElapsedTime(started);
        _restUntil = DateTime.UtcNow + took * RestPerSweep;

        foreach (var directory in written)
            await submit(new DirectoryToCompare(directory), cancellationToken).ConfigureAwait(false);

        logger.LogInformation(
            "Changes beneath {Location} were not reported; {Written} of {Count} directories were written since and are compared with the index ({Elapsed} ms)",
            location, written.Count, directories.Count, (long)took.TotalMilliseconds);
    }
}
