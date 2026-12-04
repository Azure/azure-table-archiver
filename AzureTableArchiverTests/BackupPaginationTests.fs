// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
module BackupPaginationTests

open System
open System.IO
open System.Threading
open System.Threading.Tasks
open Expecto
open Microsoft.Azure.Cosmos.Table
open Moq
open AzureTableArchiver
open AzureTableArchiver.EntitySerialization

let private temporaryPath () = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString())
let private cleanup path = if Directory.Exists path then Directory.Delete(path, true)

let private mockClient query =
    let table = Mock<CloudTable>(MockBehavior.Strict, [| box (Uri "https://example.com/paged"); box (TableClientConfiguration()) |])
    table.Setup(fun t -> t.ExecuteQuerySegmentedAsync(It.IsAny<TableQuery<DynamicTableEntity>>(), It.IsAny<TableContinuationToken>()))
        .Returns<TableQuery<DynamicTableEntity>, TableContinuationToken>(fun _ token -> query token) |> ignore
    let client = Mock<CloudTableClient>(MockBehavior.Strict, [| box (StorageUri(Uri "https://example.com")); box (StorageCredentials()) |])
    client.Setup(fun c -> c.GetTableReference("paged")).Returns(table.Object) |> ignore
    client.Object

let private segment token entities =
    BackupTests.createTableQuerySegment entities |> BackupTests.setTableQuerySegmentContinuation token

[<Tests>]
let tests =
    testList "Backup pagination" [
        testAsync "Empty table stops after the first page" {
            let mutable calls = 0
            let client = mockClient (fun token ->
                calls <- calls + 1
                Expect.isNull token "The first query must have no continuation token"
                segment null [] |> Task.FromResult)
            let path = temporaryPath ()
            try
                do! Backup.dumpTableToJsonFiles client ("paged", path)
                Expect.equal calls 1 "Must stop on a null continuation token"
                Expect.isFalse (Directory.Exists path) "An empty table produces no row files"
            finally
                cleanup path
        }
        testAsync "Empty continuation pages preserve tokens and prior row contents" {
            let tokens = [| null; TableContinuationToken(); TableContinuationToken(); TableContinuationToken(); null |]
            let mutable calls = 0
            let path = temporaryPath ()
            let client = mockClient (fun token -> task {
                Expect.isLessThan calls 4 "Must stop after the final page"
                Expect.isTrue (Object.ReferenceEquals(token, tokens.[calls])) "Continuation tokens must be forwarded unchanged"
                if calls >= 2 then
                    let previous = DynamicTableEntity().LoadJson(File.ReadAllText(Path.Combine(path, "paged", "a", "one.json")))
                    Expect.equal previous.["value"].Int32Value.Value 42 "Prior page contents must be readable upon entering the next query"
                // Check prior output before yielding, then exercise an
                // asynchronously completed SDK task as well as immediate tasks.
                do! Task.Delay(1)
                let rows =
                    match calls with
                    | 1 -> [DynamicTableEntity("a", "one", "", dict ["value", EntityProperty(42)])]
                    | 3 -> [DynamicTableEntity("b", "two", "", dict ["value", EntityProperty("last")])]
                    | _ -> []
                calls <- calls + 1
                return segment tokens.[calls] rows
            })
            try
                do! Backup.dumpTableToJsonFiles client ("paged", path)
                Expect.equal calls 4 "Empty pages with continuation must not terminate the backup"
                let first = DynamicTableEntity().LoadJson(File.ReadAllText(Path.Combine(path, "paged", "a", "one.json")))
                let last = DynamicTableEntity().LoadJson(File.ReadAllText(Path.Combine(path, "paged", "b", "two.json")))
                Expect.equal first.["value"].Int32Value.Value 42 "First nonempty page content must round trip"
                Expect.equal last.["value"].StringValue "last" "Last page content must round trip"
                Expect.equal (Directory.GetFiles(path, "*.json", SearchOption.AllDirectories).Length) 2 "Every row must be written once"
            finally
                cleanup path
        }
        testAsync "Query failure propagates and stops pagination" {
            let mutable calls = 0
            let failure = InvalidOperationException("Injected SDK query failure")
            let token = TableContinuationToken()
            let client = mockClient (fun _ ->
                calls <- calls + 1
                if calls = 1 then
                    segment token [DynamicTableEntity("a", "one")] |> Task.FromResult
                else
                    Task.FromException<TableQuerySegment<DynamicTableEntity>>(failure))
            let path = temporaryPath ()
            try
                let! result = Backup.dumpTableToJsonFiles client ("paged", path) |> Async.Catch
                match result with
                | Choice2Of2 (:? AggregateException as error) ->
                    Expect.sequenceEqual (error.Flatten().InnerExceptions) [failure :> exn] "AwaitTask must preserve the SDK failure"
                | Choice2Of2 error -> Expect.isTrue (Object.ReferenceEquals(error, failure)) "Original SDK error must propagate"
                | Choice1Of2 () -> failtest "Query failure was swallowed"
                Expect.equal calls 2 "Must not query again after failure"
                Expect.isTrue (File.Exists(Path.Combine(path, "paged", "a", "one.json"))) "Completed pages remain backed up"
            finally
                cleanup path
        }
        testAsync "Filesystem failure propagates and stops pagination" {
            let mutable calls = 0
            let client = mockClient (fun _ ->
                calls <- calls + 1
                segment (TableContinuationToken()) [DynamicTableEntity("a", "one")] |> Task.FromResult)
            let path = temporaryPath ()
            // Make the destination a file, so creating the table directory fails.
            File.WriteAllText(path, "not a directory")
            try
                let! result = Backup.dumpTableToJsonFiles client ("paged", path) |> Async.Catch
                match result with
                | Choice2Of2 (:? IOException) -> ()
                | other -> failtestf "Expected an IOException, got %A" other
                Expect.equal calls 1 "No more pages may be fetched after a write failure"
            finally
                File.Delete(path)
        }
        testAsync "Cancellation during pagination stops further queries" {
            use cancellation = new CancellationTokenSource()
            let mutable calls = 0
            let client = mockClient (fun _ ->
                calls <- calls + 1
                if calls = 2 then cancellation.Cancel()
                segment (TableContinuationToken()) [DynamicTableEntity("a", $"row{calls}")] |> Task.FromResult)
            let path = temporaryPath ()
            try
                let operation = Async.StartAsTask(Backup.dumpTableToJsonFiles client ("paged", path), cancellationToken = cancellation.Token)
                let! result = operation |> Async.AwaitTask |> Async.Catch
                match result with
                | Choice2Of2 (:? OperationCanceledException) -> ()
                | other -> failtestf "Expected cancellation, got %A" other
                Expect.isTrue operation.IsCanceled "Backup task must be canceled, not successful"
                Expect.equal calls 2 "Canceled backup must not fetch another page"
                Expect.isTrue (File.Exists(Path.Combine(path, "paged", "a", "row1.json"))) "Already completed page must be preserved"
            finally
                cleanup path
        }
    ]
