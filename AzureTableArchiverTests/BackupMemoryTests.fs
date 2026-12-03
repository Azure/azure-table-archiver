// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
module BackupMemoryTests

open System
open System.IO
open System.Threading.Tasks
open Expecto
open Microsoft.Azure.Cosmos.Table
open Moq
open AzureTableArchiver
open AzureTableArchiver.EntitySerialization

let private setting name fallback =
    match Environment.GetEnvironmentVariable(name) with
    | null | "" -> fallback
    | value ->
        match Int32.TryParse(value) with
        | true, number when number > 0 -> number
        | _ -> invalidArg name "Expected a positive integer"

// Generate pages on demand. Moq's invocation history otherwise roots every
// returned Task (and its page), creating a leak in the test double itself.
let private mockClient query =
    let table = Mock<CloudTable>(MockBehavior.Strict, [| box (Uri "https://example.com/large"); box (TableClientConfiguration()) |])
    table.Setup(fun t -> t.ExecuteQuerySegmentedAsync(It.IsAny<TableQuery<DynamicTableEntity>>(), It.IsAny<TableContinuationToken>()))
        .Returns<TableQuery<DynamicTableEntity>, TableContinuationToken>(fun _ token ->
            table.Invocations.Clear()
            query token) |> ignore
    let client = Mock<CloudTableClient>(MockBehavior.Strict, [| box (StorageUri(Uri "https://example.com")); box (StorageCredentials()) |])
    client.Setup(fun c -> c.GetTableReference("large")).Returns(table.Object) |> ignore
    client.Object

let private segment entities hasMore =
    let result = BackupTests.createTableQuerySegment entities
    if hasMore then
        BackupTests.setTableQuerySegmentContinuation (TableContinuationToken()) result |> ignore
    result

let private temporaryPath () = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString())
let private cleanup path = if Directory.Exists path then Directory.Delete(path, true)

[<Tests>]
let tests =
    // Live-heap measurements must not race allocations from other tests.
    testSequenced <| testList "Backup memory" [
        testAsync "Continuation bookkeeping stays bounded across many pages" {
            let pageCount = max 100000 (setting "ARCHIVER_STRESS_PAGES" 100000)
            let mutable page = 0
            let mutable baseline = 0L
            let mutable growth = 0L
            let client = mockClient (fun _ ->
                page <- page + 1
                if page = 1000 then baseline <- GC.GetTotalMemory(true)
                if page = pageCount then growth <- GC.GetTotalMemory(true) - baseline
                // Empty continuation pages are legal, and isolate bookkeeping
                // from row payloads, serialization, and filesystem allocations.
                segment Seq.empty<DynamicTableEntity> (page < pageCount) |> Task.FromResult)
            do! Backup.dumpTableToJsonFiles client ("large", Path.GetTempPath())
            Expect.equal page pageCount "All continuation pages must be queried"
            printfn "Continuation heap growth: %d bytes over %d pages" growth (pageCount - 1000)
            Expect.isLessThan growth (2L * 1024L * 1024L) "Pending continuations must not grow with page count"
        }
        testAsync "Completed query pages can be collected during backup" {
            let references = ResizeArray<WeakReference>()
            let mutable page = 0
            let mutable livePages = 0
            let client = mockClient (fun _ ->
                GC.Collect()
                GC.WaitForPendingFinalizers()
                GC.Collect()
                livePages <- max livePages (references |> Seq.filter (fun r -> r.IsAlive) |> Seq.length)
                let entities =
                    [ for row in 0 .. 7 ->
                        DynamicTableEntity("partition", $"{page:D4}-{row:D2}", "",
                            dict [ "payload", EntityProperty(String('x', 8192)) ]) ]
                page <- page + 1
                let result = segment entities (page < 32)
                references.Add(WeakReference(result.Results))
                Task.FromResult(result))
            let path = temporaryPath ()
            try
                do! Backup.dumpTableToJsonFiles client ("large", path)
                Expect.equal page 32 "All pages must be queried"
                Expect.equal (Directory.EnumerateFiles(path, "*.json", SearchOption.AllDirectories) |> Seq.length) 256 "All rows must be written"
                Expect.isLessThan livePages 4 "Completed pages must be collectible while backup is still running"
            finally
                cleanup path
        }
        testAsync "Large table load with real JSON files" {
            if Environment.GetEnvironmentVariable("ARCHIVER_LOAD_TEST") <> "1" then
                skiptest "Set ARCHIVER_LOAD_TEST=1 to run the filesystem load test"
            let rows = setting "ARCHIVER_LOAD_ROWS" 100000
            let pageSize = setting "ARCHIVER_LOAD_PAGE_SIZE" 1000
            let payloadChars = setting "ARCHIVER_LOAD_PAYLOAD_CHARS" 8192
            let mutable written = 0
            let mutable queries = 0
            let mutable maxBoundaryLiveHeap = 0L
            let mutable expectedToken = Unchecked.defaultof<TableContinuationToken>
            let client = mockClient (fun token ->
                Expect.isTrue (Object.ReferenceEquals(token, expectedToken)) "Must forward the service continuation token unchanged"
                maxBoundaryLiveHeap <- max maxBoundaryLiveHeap (GC.GetTotalMemory(true))
                queries <- queries + 1
                let count = min pageSize (rows - written)
                let entities =
                    [ for index in written .. written + count - 1 ->
                        DynamicTableEntity($"partition{index / 1000:D6}", $"{index:D9}", "",
                            dict [ "index", EntityProperty(index)
                                   "payload", EntityProperty(String(char (int 'a' + index % 26), payloadChars)) ]) ]
                written <- written + count
                let result = segment entities (written < rows)
                expectedToken <- result.ContinuationToken
                Task.FromResult(result))
            let path = temporaryPath ()
            let timer = Diagnostics.Stopwatch.StartNew()
            try
                do! Backup.dumpTableToJsonFiles client ("large", path)
                let mutable bytes = 0L
                // Read and validate EVERY row, without materializing the file list
                // or the table. The legacy restore decoder checks wire compatibility.
                for index in 0 .. rows - 1 do
                    let filename = Path.Combine(path, "large", $"partition{index / 1000:D6}", $"{index:D9}.json")
                    let json = File.ReadAllText(filename)
                    let entity = DynamicTableEntity().LoadJson(json)
                    Expect.equal entity.["index"].Int32Value.Value index "Missing, duplicated, or corrupted row"
                    Expect.equal entity.["payload"].StringValue (String(char (int 'a' + index % 26), payloadChars)) "Corrupted payload"
                    bytes <- bytes + FileInfo(filename).Length
                Expect.equal (Directory.EnumerateFiles(path, "*.json", SearchOption.AllDirectories) |> Seq.length) rows "No extra or missing files"
                Expect.equal queries ((rows - 1) / pageSize + 1) "No pages may be skipped or fetched twice"
                Expect.isLessThan maxBoundaryLiveHeap (64L * 1024L * 1024L) "Post-GC live heap sampled at query boundaries must remain bounded"
                printfn "LOAD rows=%d pages=%d payloadChars=%d jsonBytes=%d maxBoundaryLiveHeap=%d elapsedSeconds=%.2f"
                    rows queries payloadChars bytes maxBoundaryLiveHeap timer.Elapsed.TotalSeconds
            finally
                cleanup path
        }
    ]
