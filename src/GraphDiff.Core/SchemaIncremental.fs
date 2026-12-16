namespace GraphDiff.Core

open System
open System.Collections.Generic
open System.Runtime.ExceptionServices
open System.Threading.Tasks

/// 바뀐 정의만 파싱하는 스키마 diff 입니다. 결과는 SchemaDiff.diff 로 두 문서를 통째로 비교한 것과 같습니다.
///
/// 1. 두 문서를 렉싱하고 Skim 으로 최상위 정의의 경계를 찾습니다(큰 입력이면 두 문서를 동시에).
/// 2. 같은 대상(타입과 그 extend, 디렉티브)을 가리키는 정의 묶음끼리 원본 바이트를 벡터화된 memcmp 로 비교합니다.
/// 3. 바이트가 다른 묶음만 파싱해 diff 합니다.
///
/// 바이트가 같으면 뜻도 같으므로 건너뛰어도 결과가 같습니다. 바이트가 달라도(들여쓰기만 바뀜 등)
/// 뜻이 같을 수 있지만, 그런 묶음은 파싱해 비교하므로 역시 결과가 같습니다.
/// 실제 스키마 두 판은 대부분의 정의가 그대로라 파싱할 양이 크게 줄어듭니다.
module SchemaIncremental =
    /// 이 크기(두 문서 합) 이상이면 두 문서를 다른 스레드에서 동시에 준비합니다.
    [<Literal>]
    let ParallelThreshold = 256 * 1024

    /// 두 문서에서 바뀐 정의의 토큰이 합쳐 이만큼 넘으면 old·new 를 동시에 파싱합니다.
    [<Literal>]
    let ParallelParseTokens = 20_000

    /// 조각 하나의 최소 크기입니다. 이보다 작게 쪼개면 스레드 비용이 이득보다 큽니다.
    [<Literal>]
    let ChunkSize = 128 * 1024

    let private prepareSequential (src: Source) (interner: Interner) =
        let tokens = Lexer.tokenize src
        try
            struct (tokens, Skim.schema src tokens interner)
        with _ ->
            tokens.Dispose()
            reraise ()

    /// 조각 경계 후보: 맨 앞 칸 `}` 줄 바로 다음 줄의 시작. 정의 하나가 끝나는 자리일 가능성이 높습니다.
    let private boundaries (src: Source) (chunks: int) =
        let bytes = src.Bytes
        let len = src.Length
        let pattern = [| 10uy; 125uy; 10uy |] // "\n}\n"
        let result = ResizeArray<int>(chunks + 1)
        result.Add 0
        for k in 1 .. chunks - 1 do
            let from = max (k * (len / chunks)) result[result.Count - 1]
            if from < len then
                let rel = MemoryExtensions.IndexOf(ReadOnlySpan<byte>(bytes, from, len - from), ReadOnlySpan<byte>(pattern))
                if rel >= 0 then
                    let b = from + rel + 3
                    if b < len && b > result[result.Count - 1] then result.Add b
        result.Add len
        result.ToArray()

    /// 문서를 조각으로 나눠 동시에 렉싱·훑기를 하고 이어 붙입니다.
    ///
    /// 경계는 추측입니다. 경계가 블록 문자열 안이거나 정의 가운데라면 앞 조각이 반드시
    /// "끝나지 않은 문자열/정의" 오류를 내므로(앞 조각이 오류 없이 끝났다면 그 자리는 문자열 밖, 정의 사이입니다)
    /// 그때는 처음부터 순차로 다시 합니다. 진짜 문법 오류도 순차 경로가 원래 위치로 알려 줍니다.
    let private prepareDefs (chunkSize: int) (src: Source) (interner: Interner) =
        let chunks = min (max 1 (Environment.ProcessorCount / 2)) (src.Length / chunkSize)
        if chunks < 2 then
            prepareSequential src interner
        else
            let bounds = boundaries src chunks
            let n = bounds.Length - 1
            let parts = Array.zeroCreate<TokenBuffer> n
            let defs = Array.zeroCreate<DefSpan[]> n
            let mutable failed = 0
            Parallel.For(
                0,
                n,
                fun k ->
                    try
                        let t = Lexer.tokenizeRange src bounds[k] bounds[k + 1]
                        parts[k] <- t
                        defs[k] <- Skim.schema src t interner
                    with _ ->
                        Threading.Interlocked.Exchange(&failed, 1) |> ignore
            )
            |> ignore
            if failed <> 0 then
                for t in parts do
                    if not (obj.ReferenceEquals(t, null)) then t.Dispose()
                prepareSequential src interner
            else
                // 조각마다 끝의 Eof 를 빼고 이어 붙이며 정의의 토큰 위치를 옮깁니다.
                let mutable total = 1
                let mutable defCount = 0
                for k in 0 .. n - 1 do
                    total <- total + parts[k].Count - 1
                    defCount <- defCount + defs[k].Length
                let merged = new TokenBuffer(total)
                let allDefs = Array.zeroCreate<DefSpan> defCount
                let mutable d = 0
                for k in 0 .. n - 1 do
                    let offset = merged.Count
                    for x in defs[k] do
                        allDefs[d] <- { x with FirstToken = x.FirstToken + offset; EndToken = x.EndToken + offset }
                        d <- d + 1
                    merged.AddRange(parts[k], parts[k].Count - 1)
                    parts[k].Dispose()
                merged.Add(Token.pack TokenKind.Eof src.Length 0)
                struct (merged, allDefs)

    /// 정의 키(uint64) → 같은 키 정의 묶음의 머리. 열린 주소법 테이블이라 Dictionary 보다 훨씬 쌉니다.
    /// 같은 키의 정의는 Next 로 문서 순서대로 잇습니다.
    [<Sealed>]
    type private KeyMap(defs: DefSpan[]) =
        let capacity =
            let mutable c = 16
            while c < defs.Length * 2 do
                c <- c * 2
            c
        let mask = capacity - 1
        let keys = Array.zeroCreate<uint64> capacity
        let heads = Array.create capacity -1
        let tails = Array.zeroCreate<int> capacity
        let next = Array.create defs.Length -1

        let slotOf (key: uint64) =
            // 키는 이미 해시라 아래 비트를 그대로 씁니다(비트 0 은 타입/디렉티브 구분이라 한 칸 밉니다).
            let mutable slot = int (key >>> 1) &&& mask
            while heads[slot] >= 0 && keys[slot] <> key do
                slot <- (slot + 1) &&& mask
            slot

        do
            for i in 0 .. defs.Length - 1 do
                let key = defs[i].Key
                let slot = slotOf key
                if heads[slot] < 0 then
                    keys[slot] <- key
                    heads[slot] <- i
                else
                    next[tails[slot]] <- i
                tails[slot] <- i

        member _.Next = next
        member _.Capacity = capacity
        /// slot 의 묶음 머리. 빈 칸이면 -1.
        member _.HeadAt(slot: int) = heads[slot]
        member _.KeyAt(slot: int) = keys[slot]

        /// key 묶음의 머리. 없으면 -1.
        member _.Find(key: uint64) = heads[slotOf key]

    let private prepare (chunkSize: int) (src: Source) (interner: Interner) =
        let struct (tokens, defs) = prepareDefs chunkSize src interner
        struct (tokens, defs, KeyMap defs)

    let private sameGroup (oldSrc: Source) (oldDefs: DefSpan[]) (oldNext: int[]) (oa: int) (newSrc: Source) (newDefs: DefSpan[]) (newNext: int[]) (nb: int) =
        let mutable i = oa
        let mutable j = nb
        let mutable same = true
        let mutable definitions = 0
        let kind = oldDefs[oa].Kind
        while same && i >= 0 && j >= 0 do
            let a = oldDefs[i]
            let b = newDefs[j]
            if not a.IsExtension then definitions <- definitions + 1
            same <-
                a.IsExtension = b.IsExtension
                && a.Kind = kind
                && b.Kind = kind
                && a.ByteEnd - a.ByteStart = b.ByteEnd - b.ByteStart
                && MemoryExtensions.SequenceEqual(
                    ReadOnlySpan<byte>(oldSrc.Bytes, a.ByteStart, a.ByteEnd - a.ByteStart),
                    ReadOnlySpan<byte>(newSrc.Bytes, b.ByteStart, b.ByteEnd - b.ByteStart)
                )
            i <- oldNext[i]
            j <- newNext[j]
        // 중복 정의·종류 불일치는 파서가 오류로 알려 주도록 파싱 쪽으로 보냅니다.
        same && i < 0 && j < 0 && definitions <= 1

    let private markGroup (changed: bool[]) (next: int[]) (head: int) =
        let mutable i = head
        while i >= 0 do
            changed[i] <- true
            i <- next[i]

    let private ranges (defs: DefSpan[]) (changed: bool[]) =
        let r = ResizeArray<struct (int * int)>()
        for i in 0 .. defs.Length - 1 do
            if changed[i] then r.Add(struct (defs[i].FirstToken, defs[i].EndToken))
        r.ToArray()

    let private queryKey = Skim.typeKeyOf "Query"
    let private mutationKey = Skim.typeKeyOf "Mutation"
    let private subscriptionKey = Skim.typeKeyOf "Subscription"

    let private rootFlags (map: KeyMap) =
        struct (map.Find queryKey >= 0, map.Find mutationKey >= 0, map.Find subscriptionKey >= 0)

    /// 병렬화 기준을 정해 diff 합니다. 테스트가 작은 입력으로 모든 경로(조각 나누기, 동시 파싱)를 타게 할 때 씁니다.
    let internal diffWith (chunkSize: int) (parallelThreshold: int) (parallelParseTokens: int) (oldSrc: Source) (newSrc: Source) : DiffResult =
        let prepare = prepare chunkSize
        let it = Interner()
        let struct (oldTokens, oldDefs, oldMap), struct (newTokens, newDefs, newMap) =
            if oldSrc.Length + newSrc.Length >= parallelThreshold then
                // Skim 은 인터너를 읽기만 하므로(키워드 비교) 여러 스레드가 같이 써도 됩니다.
                let task = Task.Run(fun () -> prepare oldSrc it)
                let b =
                    try
                        Ok(prepare newSrc it)
                    with e ->
                        Error e
                // 전체 diff 와 같은 순서(old 먼저)로 오류를 냅니다.
                let a = task.GetAwaiter().GetResult()
                match b with
                | Ok b -> a, b
                | Error e ->
                    let struct (t, _, _) = a
                    t.Dispose()
                    ExceptionDispatchInfo.Capture(e).Throw()
                    Unchecked.defaultof<_>
            else
                let a = prepare oldSrc it
                let b =
                    try
                        prepare newSrc it
                    with _ ->
                        let struct (t, _, _) = a
                        t.Dispose()
                        reraise ()
                a, b
        try
            let oldChanged = Array.zeroCreate<bool> oldDefs.Length
            let newChanged = Array.zeroCreate<bool> newDefs.Length
            for slot in 0 .. oldMap.Capacity - 1 do
                let oh = oldMap.HeadAt slot
                if oh >= 0 then
                    let key = oldMap.KeyAt slot
                    let nh = newMap.Find key
                    if nh < 0 then
                        markGroup oldChanged oldMap.Next oh
                    elif key = Skim.SchemaKey || not (sameGroup oldSrc oldDefs oldMap.Next oh newSrc newDefs newMap.Next nh) then
                        markGroup oldChanged oldMap.Next oh
                        markGroup newChanged newMap.Next nh
            for slot in 0 .. newMap.Capacity - 1 do
                let nh = newMap.HeadAt slot
                if nh >= 0 && oldMap.Find(newMap.KeyAt slot) < 0 then markGroup newChanged newMap.Next nh
            let oldRanges = ranges oldDefs oldChanged
            let newRanges = ranges newDefs newChanged
            let parseOld () = SchemaParser.parseCore it oldSrc oldTokens (ValueSome oldRanges) (ValueSome(rootFlags oldMap))
            // 바뀐 부분이 크면 new 쪽을 다른 스레드에서 따로 인터너를 써서 파싱하고 id 를 옮깁니다.
            let tokenCount (rs: struct (int * int)[]) = rs |> Array.sumBy (fun struct (s, e) -> e - s)
            if tokenCount oldRanges + tokenCount newRanges >= parallelParseTokens then
                let task =
                    Task.Run(fun () -> SchemaParser.parseCore (Interner()) newSrc newTokens (ValueSome newRanges) (ValueSome(rootFlags newMap)))
                let a =
                    try
                        Ok(parseOld ())
                    with e ->
                        Error e
                let b =
                    try
                        Ok(task.GetAwaiter().GetResult())
                    with e ->
                        Error e
                // 전체 diff 와 같은 순서(old 먼저)로 오류를 냅니다.
                match a, b with
                | Ok a, Ok b -> SchemaDiff.diff a (SchemaParser.remap b it)
                | Error e, _
                | _, Error e ->
                    ExceptionDispatchInfo.Capture(e).Throw()
                    Unchecked.defaultof<_>
            else
                let a = parseOld ()
                let b = SchemaParser.parseCore it newSrc newTokens (ValueSome newRanges) (ValueSome(rootFlags newMap))
                SchemaDiff.diff a b
        finally
            oldTokens.Dispose()
            newTokens.Dispose()

    let diff (oldSrc: Source) (newSrc: Source) : DiffResult =
        diffWith ChunkSize ParallelThreshold ParallelParseTokens oldSrc newSrc

    /// 두 문서를 통째로 파싱해 비교합니다(비교·검증용).
    let diffFull (oldSrc: Source) (newSrc: Source) : DiffResult =
        let it = Interner()
        let a = SchemaParser.parse it oldSrc
        let b = SchemaParser.parse it newSrc
        SchemaDiff.diff a b
