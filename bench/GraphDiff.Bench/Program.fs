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
        for name in [ "github"; "github-new"; "github-few"; "github-few-new"; "synthetic"; "synthetic-new"; "queries"; "queries-new" ] do
            let path = Path.Combine(dir, name + ".graphql")
            File.WriteAllBytes(path, Data.load name)
            printfn "%s  %d bytes" path (Data.load name).Length
        0
    | [| "profile"; name |] ->
        // 증분 스키마 diff 를 단계별로 잽니다.
        let a = Data.load name
        let b = Data.load (name + "-new")
        // 다른 프로세스 부하에 덜 흔들리도록 묶음 10개의 평균 중 최솟값을 씁니다.
        let time (label: string) (n: int) (f: unit -> int) =
            for _ in 1..300 do f () |> ignore
            let mutable best = Double.MaxValue
            let mutable r = 0
            for _ in 1..10 do
                let sw = Diagnostics.Stopwatch.StartNew()
                for _ in 1 .. n / 10 do r <- f ()
                best <- min best (sw.Elapsed.TotalMilliseconds / float (n / 10))
            Console.WriteLine($"  {label,-34} {best,8:F3} ms  ({r})")
        let sa = GraphDiff.Core.Source.OfBytes a
        let sb = GraphDiff.Core.Source.OfBytes b
        let it = GraphDiff.Core.Interner()
        time "Source.OfBytes (copy) x1" 1000 (fun () -> (GraphDiff.Core.Source.OfBytes a).Length)
        time "lex x1" 1000 (fun () -> (use t = GraphDiff.Core.Lexer.tokenize sa in t.Count))
        time "lex + skim x1" 1000 (fun () ->
            use t = GraphDiff.Core.Lexer.tokenize sa
            (GraphDiff.Core.Skim.schema sa t it).Length)
        time "intern all names x1" 1000 (fun () ->
            use t = GraphDiff.Core.Lexer.tokenize sa
            let itn = GraphDiff.Core.Interner()
            for i in 0 .. t.Count - 1 do
                let tok = t[i]
                if GraphDiff.Core.Token.kind tok = GraphDiff.Core.TokenKind.Name then
                    itn.InternPadded(sa.Bytes, GraphDiff.Core.Token.start tok, GraphDiff.Core.Token.length tok) |> ignore
            itn.Count)
        time "full parse x1" 300 (fun () -> (GraphDiff.Core.SchemaParser.parse (GraphDiff.Core.Interner()) sa).Members.Length)
        time "incremental diff (Source given)" 300 (fun () -> (GraphDiff.Core.SchemaIncremental.diff sa sb).Changes.Length)
        time "incremental diff (bytes, API)" 300 (fun () -> (GraphQLDiff.DiffSchemas(ReadOnlySpan<byte>(a), ReadOnlySpan<byte>(b))).Changes.Length)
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
