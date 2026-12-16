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
        for name in [ "github"; "github-new"; "github-few"; "github-few-new"; "synthetic"; "synthetic-new"; "queries"; "queries-new"; "queries-few"; "queries-few-new" ] do
            let path = Path.Combine(dir, name + ".graphql")
            File.WriteAllBytes(path, Data.load name)
            printfn "%s  %d bytes" path (Data.load name).Length
        0
    | [| "profile"; name |] ->
        // 증분 diff 를 단계별로 잽니다(스키마·쿼리).
        let isQuery = name.StartsWith "queries"
        let a = Data.load name
        let b = Data.load (name + "-new")
        // 다른 프로세스 부하에 덜 흔들리도록 묶음 10개의 평균 중 최솟값을 씁니다.
        let time (label: string) (n: int) (f: unit -> int) =
            for _ in 1 .. max 20 (n / 5) do f () |> ignore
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
        let skim = if isQuery then GraphDiff.Core.Skim.query else GraphDiff.Core.Skim.schema
        let n = if isQuery then 50 else 500
        time "Source.OfBytes (copy) x1" n (fun () -> (GraphDiff.Core.Source.OfBytes a).Length)
        time "lex x1" n (fun () -> (use t = GraphDiff.Core.Lexer.tokenize sa in t.Count))
        time "lex + skim x1" n (fun () ->
            use t = GraphDiff.Core.Lexer.tokenize sa
            (skim sa t it).Length)
        time "memcmp whole doc" n (fun () -> if MemoryExtensions.SequenceEqual(ReadOnlySpan(sa.Bytes, 0, sa.Length), ReadOnlySpan(sb.Bytes, 0, min sa.Length sb.Length)) then 1 else 0)
        let full () = if isQuery then GraphDiff.Core.QueryIncremental.diffFull sa sb else GraphDiff.Core.SchemaIncremental.diffFull sa sb
        let inc () = if isQuery then GraphDiff.Core.QueryIncremental.diff sa sb else GraphDiff.Core.SchemaIncremental.diff sa sb
        time "full diff (Source given)" (n / 5) (fun () -> (full ()).Changes.Length)
        time "incremental diff (Source given)" n (fun () -> (inc ()).Changes.Length)
        time "incremental diff (bytes, API)" n (fun () ->
            (if isQuery then GraphQLDiff.DiffQueries(ReadOnlySpan<byte>(a), ReadOnlySpan<byte>(b))
             else GraphQLDiff.DiffSchemas(ReadOnlySpan<byte>(a), ReadOnlySpan<byte>(b))).Changes.Length)
        // 따뜻한 상태에서 단계별 시간: 200회의 단계별 누적 시각을 평균하고 단계 사이 시간도 보입니다.
        let sums = Collections.Generic.Dictionary<string, float>()
        let order = ResizeArray<string>()
        GraphDiff.Core.Incremental.Trace <-
            Action<string, float>(fun label ms ->
                if not (sums.ContainsKey label) then
                    sums[label] <- 0.0
                    order.Add label
                sums[label] <- sums[label] + ms)
        let runs = if isQuery then 50 else 200
        for _ in 1..runs do
            inc () |> ignore
        let mutable prev = 0.0
        Console.WriteLine "  -- phases (mean cumulative / step)"
        for label in order do
            let m = sums[label] / float runs
            Console.WriteLine($"    {label,-36} {m,8:F3} ms  +{m - prev,7:F3}")
            prev <- m
        GraphDiff.Core.Incremental.Trace <- null
        0
    | [| "ab"; name |] ->
        // 같은 프로세스에서 경로들을 번갈아 돌려 최솟값을 비교합니다(다른 프로세스 부하가 있을 때).
        let isQuery = name.StartsWith "queries"
        let sa = GraphDiff.Core.Source.OfBytes(Data.load name)
        let sb = GraphDiff.Core.Source.OfBytes(Data.load (name + "-new"))
        let I = GraphDiff.Core.Incremental.ChunkSize
        let T = GraphDiff.Core.Incremental.ParallelThreshold
        let P = GraphDiff.Core.Incremental.ParallelParseTokens
        let A = GraphDiff.Core.Incremental.AlignMaxChanged
        let run headers align =
            if isQuery then GraphDiff.Core.QueryIncremental.diffWith I T P headers align sa sb
            else GraphDiff.Core.SchemaIncremental.diffWith I T P headers align sa sb
        let variants =
            [| "full parse", (fun () -> if isQuery then GraphDiff.Core.QueryIncremental.diffFull sa sb else GraphDiff.Core.SchemaIncremental.diffFull sa sb)
               "both full lex", (fun () -> run false 0.0)
               "old full lex + align", (fun () -> run false A)
               "old headers + align", (fun () -> run true A)
               "both headers", (fun () -> run true 0.0) |]
        let best = Array.create variants.Length Double.MaxValue
        let iters = if isQuery then 5 else 50
        for round in 1..30 do
            for v in 0 .. variants.Length - 1 do
                let f = snd variants[v]
                let sw = Diagnostics.Stopwatch.StartNew()
                for _ in 1..iters do f () |> ignore
                if round > 3 then best[v] <- min best[v] (sw.Elapsed.TotalMilliseconds / float iters)
        for v in 0 .. variants.Length - 1 do
            Console.WriteLine($"  {fst variants[v],-24} {best[v],8:F3} ms")
        0
    | [| "check" |] ->
        // 벤치 입력마다 증분 diff 와 전체 파싱 diff 가 같은 변경을 내는지 확인합니다.
        let key (r: GraphDiff.Core.DiffResult) = r.Changes |> Array.map (fun c -> c.Kind, c.Severity, c.Path, c.Message)
        let mutable ok = true
        for name in [ "github"; "github-few"; "synthetic"; "queries"; "queries-few" ] do
            let a = GraphDiff.Core.Source.OfBytes(Data.load name)
            let b = GraphDiff.Core.Source.OfBytes(Data.load (name + "-new"))
            let isQuery = name.StartsWith "queries"
            let inc = if isQuery then GraphDiff.Core.QueryIncremental.diff a b else GraphDiff.Core.SchemaIncremental.diff a b
            let full = if isQuery then GraphDiff.Core.QueryIncremental.diffFull a b else GraphDiff.Core.SchemaIncremental.diffFull a b
            let same = key inc = key full
            ok <- ok && same
            Console.WriteLine($"{name,-12} {a.Length,9} bytes  {inc.BreakingCount} breaking / {inc.DangerousCount} dangerous / {inc.SafeCount} safe  same-as-full={same}")
        if ok then 0 else 1
    | _ ->
        BenchmarkSwitcher.FromAssembly(typeof<Benchmarks.Lex>.Assembly).Run(argv) |> ignore
        0
