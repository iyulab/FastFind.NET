using FastFind.Interfaces;
using FastFind.Models;

namespace FastFind.Indexing;

/// <summary>
/// Reads one directory again and makes the index hold what is in it, for a change a monitor reports that says
/// <em>that</em> a directory changed and not <em>what</em> is in it now.
/// </summary>
/// <remarks>
/// <para>
/// A file system reports a directory once, whatever it holds. A folder moved in from another parent, or from outside the
/// monitored locations, is one «created» without a word about its contents; a watcher that merges events reports a folder moved
/// away and made again as «created» too, and a rename whose first half was lost names an old path the index never held. None of
/// these can be applied as a move, so the directory is listed the way an indexing pass lists it, entries that are gone
/// from the file system are removed, and the ones the pass would admit are added.
/// </para>
/// <para>
/// A burst is not listed over and over: a directory reported before a listing of it (or of a directory above it) began was read
/// by that listing. A deletion or a rename that touches the listed tree ends that knowledge.
/// </para>
/// <para>
/// Reports are applied some time after they were made, so a path may be gone when its turn comes: a folder is made, another is
/// moved into it, and it is renamed, all within a moment. What was reported there and could not be looked at is remembered
/// until its deletion or rename is applied, and a rename of a tree with such a gap reads the new path instead of carrying
/// an incomplete picture over.
/// </para>
/// </remarks>
internal sealed class DirectoryReading(ISearchIndex index, IFileSystemProvider provider, FullIndexNotice fullIndex)
{
    private const int RememberedListings = 32;

    // Its deletion or rename is already on its way when a path is found gone, so an entry lives briefly.
    private const int RememberedGaps = 4096;

    private readonly object _gate = new();
    private readonly List<(string Path, DateTime StartedUtc, DateTime EndedUtc)> _listings = [];
    private readonly List<string> _gaps = [];
    private readonly HashSet<string> _afterPass = new(StringComparer.Ordinal);
    private int _passes;

    /// <summary>What a reading did.</summary>
    /// <param name="Added">Entries added or refreshed.</param>
    /// <param name="Removed">Entries removed because they are gone from the file system, or no longer belong to the index.</param>
    /// <param name="CapReached">True when the index was too full to take everything, for the first time since it had room.</param>
    public readonly record struct Outcome(int Added, int Removed, bool CapReached);

    /// <summary>A pass begins: a directory reported from now on is read when it has ended.</summary>
    public void BeginPass()
    {
        lock (_gate)
        {
            _passes++;
            _listings.Clear();
        }
    }

    /// <summary>Whether a pass is running.</summary>
    public bool PassRunning
    {
        get { lock (_gate) return _passes > 0; }
    }

    /// <summary>A pass has ended.</summary>
    /// <returns>The directories reported while it ran; the caller reads them now.</returns>
    public IReadOnlyList<string> EndPass()
    {
        lock (_gate)
        {
            if (_passes > 0) _passes--;
            if (_passes > 0 || _afterPass.Count == 0) return [];
            var waiting = _afterPass.ToArray();
            _afterPass.Clear();
            return waiting;
        }
    }

    /// <summary>A deletion or a rename at <paramref name="path"/>: what a listing said of that tree no longer stands.</summary>
    public void Forget(string? path)
    {
        if (string.IsNullOrEmpty(path)) return;
        lock (_gate)
        {
            _listings.RemoveAll(l => Overlap(path, l.Path));
            _gaps.RemoveAll(g => IsAtOrUnder(g, path));
        }
    }

    /// <summary>Something was reported at <paramref name="path"/> and it was gone before it could be looked at.</summary>
    public void Missed(string path)
    {
        lock (_gate)
        {
            if (_gaps.Count == RememberedGaps) _gaps.RemoveAt(0);
            _gaps.Add(path);
        }
    }

    /// <summary>
    /// Whether moving what the index holds of <paramref name="oldPath"/> gives a whole picture of the new path. Ask before
    /// <see cref="Forget"/>.
    /// </summary>
    /// <param name="oldPath">The old path of the rename, or <c>null</c> when it was not reported.</param>
    /// <param name="isDirectory">What is at the new path now; <c>null</c> when nothing is.</param>
    /// <param name="reported">When the monitor reported the rename.</param>
    /// <param name="cancellationToken">Cancels the look-up.</param>
    public async Task<bool> CarriesAsync(string? oldPath, bool? isDirectory, DateTime reported, CancellationToken cancellationToken)
    {
        if (isDirectory == false) return true; // a file is its own whole picture
        if (string.IsNullOrEmpty(oldPath)) return false;

        lock (_gate)
        {
            if (_gaps.Exists(g => Overlap(g, oldPath)) || _afterPass.Any(d => Overlap(d, oldPath))) return false;

            // Renamed while a listing ran over it: the listing may have met it half moved.
            var reportedUtc = reported.ToUniversalTime();
            if (_listings.Exists(l => reportedUtc >= l.StartedUtc && reportedUtc <= l.EndedUtc && IsAtOrUnder(oldPath, l.Path))) return false;
        }

        return isDirectory == true
            ? await HoldsAsync(oldPath, cancellationToken).ConfigureAwait(false)
            : await index.ContainsAsync(oldPath, cancellationToken).ConfigureAwait(false);
    }

    private static bool IsAtOrUnder(string path, string directory) => SearchQueryEvaluator.IsUnder(path, directory, includeSubdirectories: true);

    private static bool Overlap(string a, string b) => IsAtOrUnder(a, b) || IsAtOrUnder(b, a);

    private async Task<bool> HoldsAsync(string path, CancellationToken cancellationToken)
    {
        if (await index.ContainsAsync(path, cancellationToken).ConfigureAwait(false)) return true;
        await foreach (var _ in index.GetByDirectoryAsync(path, recursive: true, cancellationToken).ConfigureAwait(false))
            return true;
        return false;
    }

    /// <summary>
    /// Makes the index hold what is in <paramref name="directory"/> now. The directory's own entry is the caller's, as for any
    /// change it applies.
    /// </summary>
    /// <param name="directory">The directory, as the file system describes it.</param>
    /// <param name="reported">When the monitor reported it.</param>
    /// <param name="options">The options of the last pass.</param>
    /// <param name="beneathSkippedDirectory">Whether it lies beneath a directory a pass does not enter.</param>
    /// <param name="cancellationToken">Cancels the listing; nothing is changed by a listing that did not end.</param>
    public async Task<Outcome> ReadAsync(
        FileItem directory, DateTime reported, IndexingOptions options, bool beneathSkippedDirectory, CancellationToken cancellationToken)
    {
        var path = directory.FullPath;
        var started = DateTime.UtcNow;
        lock (_gate)
        {
            if (_passes > 0)
            {
                _afterPass.Add(path);
                return default;
            }

            var reportedUtc = reported.ToUniversalTime();
            if (_listings.Exists(l => reportedUtc <= l.StartedUtc && SearchQueryEvaluator.IsUnder(path, l.Path, includeSubdirectories: true)))
                return default;
        }

        if (DepthBelowLocation(path, options) is not { } depth)
            return default; // not in a location the pass read

        var entered = Enters(directory, options, depth, beneathSkippedDirectory);

        var listed = new List<FastFileItem>();
        if (entered)
        {
            await foreach (var item in provider.EnumerateFilesAsync([path], ForDirectory(options, depth), cancellationToken).ConfigureAwait(false))
                listed.Add(item.ToFastFileItem());

            // A provider that sees cancellation ends its enumeration quietly, so an end is not yet a whole listing.
            cancellationToken.ThrowIfCancellationRequested();
            if (!await provider.ExistsAsync(path, cancellationToken).ConfigureAwait(false))
            {
                Missed(path); // gone while it was read; its deletion or rename is reported by itself
                return default;
            }
        }

        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var present = new HashSet<string>(listed.Count, comparer);
        foreach (var item in listed) present.Add(item.FullPath);

        var held = new HashSet<string>(comparer);
        var absent = new List<string>();
        await foreach (var item in index.GetByDirectoryAsync(path, recursive: true, cancellationToken).ConfigureAwait(false))
        {
            if (comparer.Equals(item.FullPath, path)) continue;
            if (present.Contains(item.FullPath)) held.Add(item.FullPath);
            else absent.Add(item.FullPath);
        }

        var removed = 0;
        foreach (var entry in absent)
        {
            // Not listed is not the same as gone: a subdirectory that could not be opened lists nothing.
            if (entered && await provider.ExistsAsync(entry, cancellationToken).ConfigureAwait(false)) continue;
            if (await index.RemoveAsync(entry, cancellationToken).ConfigureAwait(false)) removed++;
        }

        var full = false;
        if (options.MaxFileCount is { } cap && listed.Count > held.Count)
        {
            var room = Math.Max(0, cap - index.Count);
            var kept = new List<FastFileItem>(listed.Count);
            foreach (var item in listed)
            {
                if (held.Contains(item.FullPath)) kept.Add(item);
                else if (room > 0) { room--; kept.Add(item); }
                else full = true;
            }
            listed = kept;
        }

        if (listed.Count > 0)
            await index.AddBatchAsync(listed, cancellationToken).ConfigureAwait(false);

        lock (_gate)
        {
            if (_listings.Count == RememberedListings) _listings.RemoveAt(0);
            _listings.Add((path, started, DateTime.UtcNow));
        }

        return new Outcome(listed.Count, removed, full && fullIndex.FirstRefusal());
    }

    /// <summary>
    /// What differs between a directory's own entries and what the index holds of them, as the changes that were not reported:
    /// removals first, then what is new, then files with another size or time. The caller applies them like reported ones.
    /// </summary>
    /// <remarks>
    /// Only the directory itself is listed. A new subdirectory is a creation, which reads what is in it; one whose time is not
    /// the one the index holds is handed back to be compared too.
    /// </remarks>
    /// <param name="directory">The directory, as the file system describes it.</param>
    /// <param name="options">The options of the last pass.</param>
    /// <param name="beneathSkippedDirectory">Whether it lies beneath a directory a pass does not enter.</param>
    /// <param name="cancellationToken">Cancels the listing.</param>
    public async Task<IReadOnlyList<FileChangeEventArgs>> CompareAsync(
        FileItem directory, IndexingOptions options, bool beneathSkippedDirectory, CancellationToken cancellationToken)
    {
        var path = directory.FullPath;
        if (DepthBelowLocation(path, options) is not { } depth || !Enters(directory, options, depth, beneathSkippedDirectory))
            return [];

        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var listed = new Dictionary<string, FastFileItem>(comparer);
        var own = ForDirectory(options, depth);
        own.MaxDepth = 0;
        await foreach (var item in provider.EnumerateFilesAsync([path], own, cancellationToken).ConfigureAwait(false))
        {
            if (!comparer.Equals(item.FullPath, path)) listed[item.FullPath] = item.ToFastFileItem();
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (!await provider.ExistsAsync(path, cancellationToken).ConfigureAwait(false))
            return []; // gone; the directory that held it was written too

        var removed = new List<FileChangeEventArgs>();
        var modified = new List<FileChangeEventArgs>();
        await foreach (var held in index.GetByDirectoryAsync(path, recursive: false, cancellationToken).ConfigureAwait(false))
        {
            if (comparer.Equals(held.FullPath, path)) continue;
            if (!listed.Remove(held.FullPath, out var now))
            {
                // Not listed is not the same as gone, as in ReadAsync.
                if (!await provider.ExistsAsync(held.FullPath, cancellationToken).ConfigureAwait(false))
                    removed.Add(new FileChangeEventArgs(FileChangeType.Deleted, held.FullPath));
            }
            else if (now.IsDirectory != held.IsDirectory)
            {
                // The name stands for something else now.
                removed.Add(new FileChangeEventArgs(FileChangeType.Deleted, held.FullPath));
                listed[held.FullPath] = now;
            }
            else if (held.ModifiedTime.Ticks != 0
                && (!SameTime(held.ModifiedTime, now.ModifiedTime) || (!now.IsDirectory && now.Size != held.Size)))
            {
                modified.Add(new FileChangeEventArgs(FileChangeType.Modified, held.FullPath));

                // Another directory may have taken this one's name, and it brings its own, older time with it.
                if (now.IsDirectory) modified.Add(new DirectoryToCompare(held.FullPath));
            }
        }

        // A full index refuses new entries; what it lacks for that reason is not a change nobody reported.
        var room = options.MaxFileCount is { } cap ? Math.Max(0, cap - index.Count) + removed.Count : long.MaxValue;
        foreach (var created in listed.Keys)
        {
            if (room-- <= 0) break;
            removed.Add(new FileChangeEventArgs(FileChangeType.Created, created));
        }

        removed.AddRange(modified);
        return removed;
    }

    /// <summary>Whether a time the index holds is the file system's; a store may keep whole seconds.</summary>
    private static bool SameTime(DateTime held, DateTime now)
    {
        var (a, b) = (held.ToUniversalTime().Ticks, now.ToUniversalTime().Ticks);
        return a == b || (a % TimeSpan.TicksPerSecond == 0 && a == b - b % TimeSpan.TicksPerSecond);
    }

    /// <summary>Whether a pass lists what is in <paramref name="directory"/>, <paramref name="depth"/> levels below a location.</summary>
    private static bool Enters(FileItem directory, IndexingOptions options, int depth, bool beneathSkippedDirectory)
    {
        // A pass starts in its location whatever that is; the root of a drive is hidden and a system directory.
        if (depth == 0) return true;

        var isLink = (directory.Attributes & FileAttributes.ReparsePoint) != 0;
        return !beneathSkippedDirectory
            && IndexingAdmission.Admits(directory, options)
            && !(isLink && !options.FollowSymlinks)
            && !(options.MaxDepth is { } deepest && depth > deepest);
    }

    /// <summary>How many levels <paramref name="path"/> lies below the deepest location that holds it; <c>null</c> when none does.</summary>
    private static int? DepthBelowLocation(string path, IndexingOptions options)
    {
        string? location = null;
        foreach (var candidate in options.GetEffectiveSearchLocations())
        {
            if (!string.IsNullOrWhiteSpace(candidate) && SearchQueryEvaluator.IsUnder(path, candidate, includeSubdirectories: true)
                && (location is null || candidate.Length > location.Length))
                location = candidate;
        }

        if (location is null) return null;

        var depth = 0;
        for (var directory = path; !string.IsNullOrEmpty(directory) && !SearchQueryEvaluator.IsUnder(directory, location, includeSubdirectories: false);
             directory = Path.GetDirectoryName(directory))
            depth++;
        return depth;
    }

    /// <summary>The pass's rules, for a listing that starts <paramref name="depth"/> levels below a location.</summary>
    private static IndexingOptions ForDirectory(IndexingOptions options, int depth) => new()
    {
        ExcludedPaths = options.ExcludedPaths,
        ExcludedExtensions = options.ExcludedExtensions,
        IncludeHidden = options.IncludeHidden,
        IncludeSystem = options.IncludeSystem,
        MaxFileSize = options.MaxFileSize,
        MaxDepth = options.MaxDepth - depth,
        FollowSymlinks = options.FollowSymlinks,
        ParallelThreads = 1,
        BatchSize = options.BatchSize,
        // Sizes and times are read with each entry, as for any other change a monitor reports.
        CollectFileMetadata = true,
        EnableMonitoring = false,
    };
}
