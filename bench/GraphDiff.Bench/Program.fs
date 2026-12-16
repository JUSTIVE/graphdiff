module GraphDiff.Bench.Program

open System
open System.IO
open BenchmarkDotNet.Running
open GraphDiff

[<EntryPoint>]
let main argv =
    match argv with
    | [| "dump"; dir |] ->
        // 다른 도구(graphql-inspector 등)와 비교할 수 있게 입력을 파일로 씁니다.
        Directory.CreateDirectory dir |> ignore
        for name in [ "github"; "github-new"; "synthetic"; "synthetic-new"; "queries"; "queries-new" ] do
            let path = Path.Combine(dir, name + ".graphql")
            File.WriteAllBytes(path, Data.load name)
            printfn "%s  %d bytes" path (Data.load name).Length
        0
    | [| "check" |] ->
        // 벤치 입력이 모두 파싱되고 diff 가 변경을 찾는지 빠르게 확인합니다.
        for name in [ "github"; "synthetic" ] do
            let r = GraphQLDiff.DiffSchemas(ReadOnlySpan<byte>(Data.load name), ReadOnlySpan<byte>(Data.load (name + "-new")))
            printfn "%-10s %6d bytes  %d breaking / %d dangerous / %d safe" name (Data.load name).Length r.BreakingCount r.DangerousCount r.SafeCount
        let r = GraphQLDiff.DiffQueries(ReadOnlySpan<byte>(Data.load "queries"), ReadOnlySpan<byte>(Data.load "queries-new"))
        printfn "%-10s %6d bytes  %d breaking / %d dangerous / %d safe" "queries" (Data.load "queries").Length r.BreakingCount r.DangerousCount r.SafeCount
        0
    | _ ->
        BenchmarkSwitcher.FromAssembly(typeof<Benchmarks.Lex>.Assembly).Run(argv) |> ignore
        0
