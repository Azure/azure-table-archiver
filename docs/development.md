Development Guide
========

The AzureTableArchiver is broken into several modules.

### Domain.fs
The Domain module contains general type definitions for both structure and behavior.
These provide a general API surface for testing and help define the purpose of the
implementations.

### EntitySerialization.fs
THe EntitySerialization module handles the logic of processing table records generically
as DynamicTableEntity objects. These are converted to and from JSON for persisting to
the local file system and blob storage.

_Currently, etags are not stored. This may be a useful enhancement to prevent restoring
over newer data._

### Backup.fs
The Backup module queries table records, converts results to JSON, and stores them in
the local file system.

### ContainerSync.fs
The ContainerSync module synchronizes the local directory to and from blob storage. It
relies on the Data Movement library for efficient and reliable transfer.

### Restore.fs
The Restore module deserializes JSON records from the file system and uploads them to
tables in the target storage account. It uses InsertOrReplace to create or replace 
records in the table.

Building
--------

Prerequisites - dotnet 10.0.

If you have `make` installed, common build and test scenarios are covered in the file.

* `make build` - restores dependencies and builds
* `make test` - restore dependencies, builds, and runs tests
* `make check` - typically run after `make build`, this will run tests without building again
* `make clean` - removes any existing restore or build artifacts
* `make all` - runs `build` and then `check`

Alternatively, use the standard `dotnet build` and `dotnet test` commands at the 
solution level.

Testing
-------

Testing uses `Expecto` for F# friendly assertions, parallel execution, and native
`async` support. The Azure client library calls are mocked using `Moq` so application
logic can be tested without requiring interaction with a storage account. This is not 
always easy, as some Azure SDK's have sealed classes with internal constructors and 
require reflection to fully mock.

### Large-table memory regression

`BackupMemoryTests.fs` generates mock `Microsoft.Azure.Cosmos.Table` pages on
demand, without holding the table in the test fixture. It clears Moq invocation
history because recorded return tasks would otherwise retain every result page.
The normal suite covers 100,000 continuation pages and verifies that completed
page contents are collectible. `BackupPaginationTests.fs` covers empty pages,
token forwarding, asynchronous query completion, JSON round trips, query and
filesystem failures, and cancellation. Prior-page JSON contents are checked on
entry to the next query callback, before its asynchronous delay.

The filesystem load test is opt-in. Build first, then apply the managed-heap cap
to the test process (not the compiler):

```sh
dotnet build -c Release -warnaserror
DOTNET_GCHeapHardLimit=0x8000000 \
ARCHIVER_LOAD_TEST=1 \
ARCHIVER_STRESS_PAGES=3000000 \
dotnet AzureTableArchiverTests/bin/Release/net10.0/AzureTableArchiverTests.dll \
  --sequenced --summary
```

This runs the complete suite, including 3,000,000 synthetic empty continuation
pages and 100,000 real JSON files containing 8,192-character string payloads.
Every file is read back through the restore decoder and checked for its row
index and complete payload. Files are removed in `finally`, including on failure.
The 128 MiB cap limits the managed GC heap, not total process RSS.

Optional positive-integer settings:

| Variable | Default | Meaning |
| --- | ---: | --- |
| `ARCHIVER_STRESS_PAGES` | 100000 | Continuation-only page count (minimum 100000) |
| `ARCHIVER_LOAD_ROWS` | 100000 | Number of row files |
| `ARCHIVER_LOAD_PAGE_SIZE` | 1000 | Rows generated per query page |
| `ARCHIVER_LOAD_PAYLOAD_CHARS` | 8192 | Characters in each row's string payload |

See [the issue #11 validation report](issue-11-validation.md) for before/after
results and test limitations.
