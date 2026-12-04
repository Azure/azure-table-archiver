# Issue #11: large-table backup memory validation

Issue: https://github.com/Azure/azure-table-archiver/issues/11

The issue reports that backing up large tables runs out of memory, but provides
no body, stack trace, table size, or comments. The repository uses
`Microsoft.Azure.Cosmos.Table` 1.0.8, so tests mock that SDK, not
`Azure.Data.Tables`. No production SDK migration or archive-format change is
necessary.

## Finding and fix

`Backup.dumpTableToJsonFiles` paginates recursively inside an F# async workflow.
Using `do! queryAndWrite nextToken` leaves a completion continuation pending for
each page until the entire backup finishes. The table data is already processed
one page at a time, but the bookkeeping grows with the total number of pages.

Use `return! queryAndWrite nextToken` to make the recursion tail-position async
composition. Previously completed pages no longer need a pending completion
continuation. Query order, continuation tokens, JSON format, filesystem layout,
error propagation, cancellation, and the public API are unchanged.

## Reproduction and before/after evidence

Tests run locally on Linux ARM64 using .NET SDK 10.0.404, with mocked Azure SDK
calls and real filesystem writes. The original 23-test suite passed before the
change.

A regression test generates 100,000 empty continuation pages, measuring retained
managed heap at page 1,000 and page 100,000. Empty pages are permitted by the SDK
contract and isolate continuation overhead from serialization and I/O. Moq
invocation history is cleared before each generated response; otherwise Moq
itself retains returned tasks and their pages.

| Implementation | Retained heap growth over 99,000 pages | Outcome |
| --- | ---: | --- |
| Original `do!` | 6,340,144 bytes | Fails the 2 MiB growth budget |
| Tail-position `return!` | 8,176 bytes | Passes |

A separate test uses weak references to page result lists during 32 real,
nonempty page writes, ensuring that completed row payloads remain collectible
while the backup is still running. This test passes on both versions: retained
row payloads were not the demonstrated leak.

With the original implementation restored temporarily, the 3,000,000-page test
under a 128 MiB managed-heap cap did not finish within 180 seconds and was
terminated by the command timeout. This is a timeout, not a captured
OutOfMemoryException. The fixed version completed the same continuation stress
and the filesystem load test in the run below.

## Constrained-memory load run

Command (after a Release build):

```sh
DOTNET_GCHeapHardLimit=0x8000000 \
ARCHIVER_LOAD_TEST=1 \
ARCHIVER_STRESS_PAGES=3000000 \
/usr/bin/time -v dotnet \
  AzureTableArchiverTests/bin/Release/net10.0/AzureTableArchiverTests.dll \
  --filter 'Backup memory' --sequenced --summary
```

Observed results:

- Three memory/load tests passed; none failed or were skipped.
- 3,000,000 synthetic continuation-only pages completed.
- Retained heap growth over the last 2,999,000 pages: -400 bytes (GC noise).
- 100,000 distinct row files written across 100 pages and 100 partitions.
- Each row contained an index and an 8,192-character string payload.
- Total JSON bytes: 827,488,890.
- Every file was decoded using the existing restore decoder and checked against
  its expected index and complete payload; total file count was also checked.
- Maximum sampled post-GC live managed heap at page boundaries: 18,232,032 bytes.
- Filesystem load and full read-back: 73.55 seconds, excluding cleanup.
- Entire three-test run, including cleanup: 76.83 seconds.
- Maximum process RSS: 175,988 KiB. The managed-heap cap does not cap total RSS.
- Process exit status: 0.

## Other verification

- Release solution build with `-warnaserror`: zero warnings and zero errors.
- Debug solution tests: 30 passed; the opt-in filesystem load test was skipped.
- Release solution tests: 30 passed; the opt-in filesystem load test was skipped.
- Complete Release suite with `ARCHIVER_LOAD_TEST=1`, 3,000,000 continuation
  pages, and the 128 MiB managed-heap cap: 31 passed, none skipped, in 73.78
  seconds. This repeat wrote and verified the same 827,488,890 JSON bytes;
  maximum sampled live heap was 18,338,424 bytes.
- Pagination tests cover an empty table, leading/intermediate empty pages,
  exact continuation-token forwarding, asynchronously completed SDK requests,
  prior-page JSON contents readable on entry to the next query callback,
  JSON round trips, query failure, filesystem failure, and cancellation during
  pagination.
- Existing tests continue to cover multi-table backups and all supported
  serialized property types.

See [development.md](development.md#large-table-memory-regression) for the
complete-suite load command and configurable load sizes.

## Scope and limitations

This establishes and fixes unbounded per-page continuation growth. With no
production diagnostics in the issue, it cannot establish that this was the only
source of memory pressure in the reporter's environment. Simultaneous tables
still run in parallel as before, and serializer allocation behavior is unchanged.
No live Azure service, network retries, or throttling were exercised. Runtime
tests use .NET 10; both library targets (`net5.0` and `netstandard2.1`) compile,
but the tests do not run on the unsupported .NET 5 runtime.
