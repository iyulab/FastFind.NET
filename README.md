# FastFind.NET

Cross-platform file search for .NET 10: one query definition on every backend, NTFS change-journal enumeration, live monitoring, and an optional disk-backed index

[![License](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)
[![.NET](https://img.shields.io/badge/.NET-10.0-blue.svg)](https://dotnet.microsoft.com/)
[![Build Status](https://github.com/iyulab/FastFind.NET/actions/workflows/dotnet.yml/badge.svg)](https://github.com/iyulab/FastFind.NET/actions/workflows/dotnet.yml)

## Packages

| Package | Version | Description |
|---------|---------|-------------|
| **FastFind.Core** | [![NuGet](https://img.shields.io/nuget/v/FastFind.Core.svg)](https://www.nuget.org/packages/FastFind.Core) | Core interfaces, the query evaluator, StringPool |
| **FastFind.Windows** | [![NuGet](https://img.shields.io/nuget/v/FastFind.Windows.svg)](https://www.nuget.org/packages/FastFind.Windows) | NTFS change-journal enumeration and monitoring |
| **FastFind.Unix** | [![NuGet](https://img.shields.io/nuget/v/FastFind.Unix.svg)](https://www.nuget.org/packages/FastFind.Unix) | Linux/macOS parallel enumeration, file monitoring |
| **FastFind.SQLite** | [![NuGet](https://img.shields.io/nuget/v/FastFind.SQLite.svg)](https://www.nuget.org/packages/FastFind.SQLite) | Disk-backed persistent index |

## Key Features

- **One definition of a query**: `SearchQueryEvaluator` decides what matches, so every backend returns the same set; a
  case-insensitive text query is the runtime's ordinal-ignore-case search
- **NTFS change-journal enumeration** (Windows, administrator): 136,000–177,000 records/sec measured
  here; sizes and timestamps are opt-in, because a journal record carries neither
- **Parallel BFS Enumeration** (Linux/macOS): Channel-based depth-aware parallel traversal
- **Real-Time Monitoring**: USN Journal (Windows) / inotify (Linux) / FSEvents (macOS)
- **Disk-Backed Index**: Keep the index in SQLite instead of memory — footprint stays flat as the corpus grows
- **Memory Optimized**: paths and names are interned, so a repeated directory prefix is stored once
- **Auto Platform Detection**: ModuleInitializer auto-registration

## Installation

```bash
dotnet add package FastFind.Core

# Platform-specific (auto-registered at runtime)
dotnet add package FastFind.Windows    # Windows
dotnet add package FastFind.Unix       # Linux / macOS

dotnet add package FastFind.SQLite     # Optional: persistent index
```

## Quick Start

```csharp
using FastFind;

// Platform auto-detected — creates Windows, Linux, or macOS engine
using var engine = FastFinder.CreateSearchEngine();

await engine.StartIndexingAsync(new IndexingOptions
{
    SpecificDirectories = [@"D:\Projects"],         // Windows
    // MountPoints = ["/home", "/opt"],             // Linux / macOS
    ExcludedPaths = ["node_modules", ".git", "bin", "obj"],
    CollectFileMetadata = true   // sizes and timestamps on the Windows MFT path
});

while (engine.IsIndexing) await Task.Delay(500);

var results = await engine.SearchAsync(new SearchQuery
{
    BasePath = @"D:\Projects",
    SearchText = "controller",
    ExtensionFilter = ".cs",
    MaxResults = 100
});

await foreach (var file in results.Files)
{
    Console.WriteLine($"{file.Name} ({file.SizeFormatted}) - {file.DirectoryPath}");
}
```

### Keeping the index on disk

By default the index lives in memory. Give the engine a persistence store and it answers queries
from disk instead, so its footprint does not grow with the number of indexed files:

```csharp
using FastFind;
using FastFind.SQLite;

await using var store = SqlitePersistence.Create(@"D:\cache\index.db");
await store.InitializeAsync();

using var engine = FastFinder.CreateSearchEngine(store);

// Index once; the store survives the process.
await engine.StartIndexingAsync(new IndexingOptions { SpecificDirectories = [@"D:\Projects"] });
while (engine.IsIndexing) await Task.Delay(500);

Console.WriteLine($"{engine.Index!.Count} files indexed, {engine.Index.MemoryUsage} bytes held in memory");
```

Pass `PersistenceMode.MirrorInMemory` instead to keep the in-memory index for speed and use the store
purely for durability — that costs the memory of both, and is the right choice only when the corpus
comfortably fits.

The engine does not dispose a store you created; you keep ownership.

If the file at that path is not a usable index - not a database, or damaged - `InitializeAsync` throws
`IndexStoreCorruptedException`, naming the file. An index is derived from the file system, so the remedy is to delete the
file and index again; the library never deletes it for you.

A store is safe to use from several threads or tasks at once — searching while indexing needs no
coordination from the caller, because each operation takes its own pooled connection. See
[the concurrency notes](docs/api-reference.md#concurrent-use) for what a transaction covers and the
one shape that is not supported.


## Performance

What an in-memory index retains per entry, measured on two corpus sizes with
`dotnet run -c Release --project src/FastFind.Benchmarks -- --memory-retention`:

| Index | 100,000 entries | 300,000 entries |
|---|---|---|
| Windows | 387.7 B | 385.0 B |
| Unix | 371.2 B | 379.7 B |

At one file per directory — a shape that gives interning nothing to share — both roughly double.

Query latency, measured on the in-memory index at 100,000, 300,000 and 1,000,000 entries: a query that finds
its first 100 matches early answers in about a millisecond or less at every size; one that has to read the whole
corpus — a rare word, or one nothing has — takes roughly 20–50 ms at 100,000 entries and 170–320 ms at 1,000,000 (on a
shared machine, where the same code varied by a factor of two or more), growing with the corpus. The command, the other query shapes, the Unix engine's figures and the run-to-run spread are
in [docs/BENCHMARKS.md](docs/BENCHMARKS.md#query-latency).

The elevated Windows provider enumerates the NTFS change journal at **136,000–177,000 records/sec**
here, against a 200,000 target the suite asserts and does not meet. Sizes and timestamps are opt-in
(`CollectFileMetadata`) because a journal record carries neither.

Every published figure, the command that reproduces it, and the claims that were withdrawn for
having no reproducible source are in [docs/BENCHMARKS.md](docs/BENCHMARKS.md). Figures are from one
machine.

## Platform Support

| Platform | Status | Package |
|----------|--------|---------|
| Windows 10/11, Server 2019+ | Production | FastFind.Windows |
| Linux (Ubuntu, RHEL, Alpine) | Preview | FastFind.Unix |
| macOS (Ventura+) | Preview | FastFind.Unix |

## Documentation

- [Getting Started](docs/getting-started.md) — Setup, configuration, examples
- [API Reference](docs/api-reference.md) — Interface and class signatures
- [Performance Benchmarks](docs/BENCHMARKS.md) — Detailed benchmark data
- [Roadmap](docs/roadmap.md) — Development plans

## License

MIT License - see [LICENSE](LICENSE) for details.
