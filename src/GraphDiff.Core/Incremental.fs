namespace GraphDiff.Core

open System
open System.Runtime.ExceptionServices
open System.Threading.Tasks
open System.Numerics
open System.Runtime.CompilerServices

/// 바뀐 정의만 파싱하는 증분 diff 엔진입니다. 스키마·쿼리가 각자 훑기·파싱·remap·diff 를 꽂아 씁니다.
///
/// 1. 두 문서를 렉싱하고 훑어 최상위 정의의 경계와 키를 찾습니다(큰 문서는 조각마다 동시에).
/// 2. 같은 키의 정의 묶음끼리 원본 바이트를 벡터화된 memcmp 로 비교합니다. 키가 0 인 정의는 항상 파싱합니다.
/// 3. 바이트가 다른 묶음만 파싱해 diff 합니다(바뀐 부분이 크면 old·new 를 동시에 파싱하고 id 를 옮김).
///
/// 바이트가 같으면 뜻도 같으므로 건너뛰어도 결과가 같습니다. 바이트가 달라도(들여쓰기만 바뀜 등)
/// 뜻이 같을 수 있지만, 그런 묶음은 파싱해 비교하므로 역시 결과가 같습니다.
module internal Incremental =
    /// 진단용: null 이 아니면 run 이 단계마다 (단계 이름, 시작부터 걸린 ms) 를 넘깁니다.
    let mutable Trace: Action<string, float> = null

    /// 문서 하나를 훑어 최상위 정의 경계를 찾는 함수입니다(Skim.schema, Skim.query).
    type Skim = Source -> TokenBuffer -> Interner -> DefSpan[]

    /// 이 크기(두 문서 합) 이상이면 두 문서를 다른 스레드에서 동시에 준비합니다.
    [<Literal>]
    let ParallelThreshold = 256 * 1024

    /// 두 문서에서 바뀐 정의의 토큰이 합쳐 이만큼 넘으면 old·new 를 동시에 파싱합니다.
    [<Literal>]
    let ParallelParseTokens = 20_000

    /// new 를 old 에 맞추다가 바뀐 바이트가 new 의 이 비율을 넘으면 그만두고 new 를 통째로 준비합니다.
    [<Literal>]
    let AlignMaxChanged = 0.2

    /// 바뀐 정의들의 바이트가 이만큼 넘으면 동시에 렉싱하고, 묶음 비교도 동시에 합니다.
    [<Literal>]
    let ParallelLexBytes = 256 * 1024

    /// 조각 하나의 최소 크기입니다. 이보다 작게 쪼개면 스레드 비용이 이득보다 큽니다.
    [<Literal>]
    let ChunkSize = 128 * 1024

    let prepareSequential (skim: Skim) (src: Source) (interner: Interner) =
        let tokens = Lexer.tokenize src
        try
            struct (tokens, skim src tokens interner)
        with _ ->
            tokens.Dispose()
            reraise ()

    /// 조각 경계 후보: 맨 앞 칸 `}` 줄 바로 다음 줄의 시작. 정의 하나가 끝나는 자리일 가능성이 높습니다.
    let boundaries (src: Source) (chunks: int) =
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
    let prepareDefsWith (maxChunks: int) (skim: Skim) (chunkSize: int) (src: Source) (interner: Interner) =
        let chunks = min (max 1 maxChunks) (src.Length / chunkSize)
        if chunks < 2 then
            prepareSequential skim src interner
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
                        defs[k] <- skim src t interner
                    with _ ->
                        Threading.Interlocked.Exchange(&failed, 1) |> ignore
            )
            |> ignore
            if failed <> 0 then
                for t in parts do
                    if not (obj.ReferenceEquals(t, null)) then t.Dispose()
                prepareSequential skim src interner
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
    type KeyMap(defs: DefSpan[]) =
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

    /// 두 문서를 동시에 준비할 때는 코어를 반씩 나눠 씁니다.
    let prepare (skim: Skim) (chunkSize: int) (src: Source) (interner: Interner) =
        let struct (tokens, defs) = prepareDefsWith (Environment.ProcessorCount / 2) skim chunkSize src interner
        struct (tokens, defs, KeyMap defs)

    // ---- new 를 old 에 맞추기 ----------------------------------------------------

    let inline private isWs (b: byte) = b = 32uy || b = 10uy || b = 13uy || b = 9uy || b = 44uy

    [<Literal>]
    let private AnchorBytes = 32

    /// 세그먼트 앞부분 해시. 32바이트면 8바이트 읽기 네 번을 섞고, 더 짧으면 바이트 루프 해시를 씁니다.
    let private anchorHash (buf: byte[]) (pos: int) (len: int) : uint64 =
        if len = AnchorBytes then
            let a = Unsafe.ReadUnaligned<uint64>(&buf[pos])
            let b = Unsafe.ReadUnaligned<uint64>(&buf[pos + 8])
            let c = Unsafe.ReadUnaligned<uint64>(&buf[pos + 16])
            let d = Unsafe.ReadUnaligned<uint64>(&buf[pos + 24])
            let mutable h = (a * 0x9E3779B97F4A7C15UL) ^^^ BitOperations.RotateLeft(b * 0xC2B2AE3D27D4EB4FUL, 17)
            h <- h ^^^ BitOperations.RotateLeft(c * 0x165667B19E3779F9UL, 31) ^^^ BitOperations.RotateLeft(d * 0xFF51AFD7ED558CCDUL, 47)
            h <- (h ^^^ (h >>> 33)) * 0xC4CEB9FE1A85EC53UL
            h ^^^ (h >>> 29)
        else
            Interner.Hash64(buf, pos, len) ^^^ uint64 len

    /// 맞춘 new 정의는 토큰이 아직 없습니다(파싱이 필요해지면 그때 렉싱).
    [<Literal>]
    let NoTokens = -1

    /// new 를 old 의 세그먼트(정의 하나 + 뒤따르는 공백·주석)에 앞에서부터 맞춰 나가며, 어긋난 구간만
    /// 렉싱·훑기합니다. old 는 이미 다 훑은 상태여야 합니다.
    ///
    /// 맞추기가 옳은 이유: 세그먼트는 렉서가 중립 상태(문자열·주석 밖, 정의 사이)에서 시작하는 자리입니다.
    /// new 에서 중립 상태인 자리부터 old 세그먼트와 바이트가 같으면, 렉싱 결과도 같고 끝에서도 중립입니다
    /// (끝 바이트가 공백이라 뒤 토큰과 붙지도 않습니다). 어긋난 구간은 실제로 렉싱·훑기해 경계에서 오류 없이
    /// 끝나야만 받아들입니다. 그러니 경계가 블록 문자열 안에 떨어지는 경우는 걸러집니다.
    ///
    /// 바뀐 바이트가 maxChanged(비율)를 넘거나 다시 맞출 자리를 못 찾으면 ValueNone 을 돌려주고,
    /// 호출한 쪽이 new 를 통째로 준비합니다.
    /// 돌려주는 값: (바뀐 구간 토큰, new 정의, 맞춘 old 정의 인덱스(바뀐 구간 정의는 -1)).
    let alignNew (skim: Skim) (oldSrc: Source) (oldDefs: DefSpan[]) (newSrc: Source) (interner: Interner) (maxChanged: float) =
        let ob = oldSrc.Bytes
        let nb = newSrc.Bytes
        let olen = oldSrc.Length
        let nlen = newSrc.Length
        let n = oldDefs.Length
        let segStart (i: int) = oldDefs[i].ByteStart
        let segEnd (i: int) = if i + 1 < n then oldDefs[i + 1].ByteStart else olen

        let segOk (i: int) (pn: int) =
            let s = segStart i
            let e = segEnd i
            let len = e - s
            pn + len <= nlen
            && (isWs ob[e - 1] || (e = olen && pn + len = nlen))
            && MemoryExtensions.SequenceEqual(ReadOnlySpan<byte>(ob, s, len), ReadOnlySpan<byte>(nb, pn, len))

        // 세그먼트 앞부분(32바이트, 더 짧으면 전체) 해시 → 그 앞부분을 가진 세그먼트들(오름차순 체인).
        // 다시 맞출 자리를 찾을 때만 쓰므로 처음 어긋날 때 만듭니다. 할당은 배열 넷뿐입니다.
        let anchorLen (i: int) = min AnchorBytes (segEnd i - segStart i)
        let anchorCap = ref 0
        let anchorKeys: uint64[] ref = ref null
        let anchorHead: int[] ref = ref null
        let anchorNext = if n > 0 then Array.create n -1 else [||]
        let buildAnchors () =
            let mutable cap = 16
            while cap < n * 2 do
                cap <- cap * 2
            anchorCap.Value <- cap
            let keys = Array.zeroCreate<uint64> cap
            let heads = Array.create cap -1
            let tails = Array.zeroCreate<int> cap
            for i in 0 .. n - 1 do
                let h = anchorHash ob (segStart i) (anchorLen i)
                let mutable slot = int (h >>> 3) &&& (cap - 1)
                while heads[slot] >= 0 && keys[slot] <> h do
                    slot <- (slot + 1) &&& (cap - 1)
                if heads[slot] < 0 then
                    keys[slot] <- h
                    heads[slot] <- i
                else
                    anchorNext[tails[slot]] <- i
                tails[slot] <- i
            anchorKeys.Value <- keys
            anchorHead.Value <- heads

        let tokens = new TokenBuffer(1024)
        let defs = ResizeArray<DefSpan>(n + 16)
        let matched = ResizeArray<int>(n + 16)
        let changedBytes = ref 0

        /// [rs, q) 를 렉싱·훑기해 붙입니다. 경계에서 깨끗하게 끝나지 않으면 false.
        let region (rs: int) (q: int) =
            if q <= rs then
                true
            else
                let t =
                    try
                        let t = Lexer.tokenizeRange newSrc rs q
                        try
                            ValueSome(struct (t, skim newSrc t interner))
                        with _ ->
                            t.Dispose()
                            ValueNone
                    with _ ->
                        ValueNone
                match t with
                | ValueNone -> false
                | ValueSome(struct (t, ds)) ->
                    let offset = tokens.Count
                    tokens.AddRange(t, t.Count) // Eof 까지 넣어 구간을 서로 떼어 둡니다.
                    t.Dispose()
                    for d in ds do
                        defs.Add { d with FirstToken = d.FirstToken + offset; EndToken = d.EndToken + offset }
                        matched.Add -1
                    changedBytes.Value <- changedBytes.Value + (q - rs)
                    true

        /// q 에서 시작하는 앞부분(길이 len)과 같은 해시를 가진 old 세그먼트 체인의 머리. 없으면 -1.
        let candidates (q: int) (len: int) =
            if len > 0 && q + len <= nlen then
                let h = anchorHash nb q len
                let keys = anchorKeys.Value
                let heads = anchorHead.Value
                let mask = anchorCap.Value - 1
                let mutable slot = int (h >>> 3) &&& mask
                while heads[slot] >= 0 && keys[slot] <> h do
                    slot <- (slot + 1) &&& mask
                heads[slot]
            else
                -1

        let nextLine (q: int) =
            let rel = MemoryExtensions.IndexOf(ReadOnlySpan<byte>(nb, q, nlen - q), 10uy)
            if rel < 0 then nlen else q + rel + 1

        let mutable ok = true
        let mutable i = 0
        let mutable pn = 0
        // 맨 앞 공백·주석. 같으면 pending = -1(맞추는 중), 다르면 0 부터 바뀐 구간.
        let lead = if n > 0 then segStart 0 else olen
        let mutable pending = 0
        if lead <= nlen
           && (lead = 0 || isWs ob[lead - 1])
           && MemoryExtensions.SequenceEqual(ReadOnlySpan<byte>(ob, 0, lead), ReadOnlySpan<byte>(nb, 0, lead)) then
            pn <- lead
            pending <- -1
        while ok && i < n && pn < nlen do
            let mutable advanced = false
            if pending < 0 then
                // 공통 접두 길이를 벡터화된 비교 한 번으로 재고, 그 안에 통째로 든 세그먼트를 모두 받아들입니다.
                let o0 = segStart i
                let maxLen = min (olen - o0) (nlen - pn)
                let common = MemoryExtensions.CommonPrefixLength(ReadOnlySpan<byte>(ob, o0, maxLen), ReadOnlySpan<byte>(nb, pn, maxLen))
                let limit = o0 + common
                let mutable go = true
                while go && i < n do
                    let s0 = segStart i
                    let e0 = segEnd i
                    if e0 <= limit && (isWs ob[e0 - 1] || (e0 = olen && pn + (e0 - s0) = nlen)) then
                        let d = oldDefs[i]
                        let delta = pn - s0
                        defs.Add { d with ByteStart = d.ByteStart + delta; ByteEnd = d.ByteEnd + delta; FirstToken = NoTokens; EndToken = NoTokens }
                        matched.Add i
                        pn <- pn + (e0 - s0)
                        i <- i + 1
                        advanced <- true
                    else
                        go <- false
            if advanced then
                ()
            else
                if isNull anchorHead.Value then buildAnchors ()
                // 바뀐 구간 rs.. 의 끝을 찾습니다: 줄 시작 q 마다 앞부분이 맞는 old 세그먼트 j(>= i)를 찾고,
                // 세그먼트 전체가 같으며 [rs, q) 가 깨끗하게 훑어지면 받아들입니다.
                let rs = if pending >= 0 then pending else pn
                let mutable q = rs
                let mutable found = false
                let mutable failures = 0
                while not found && ok && q < nlen do
                    if q = 0 || nb[q - 1] = 10uy then
                        let lineLen = nextLine q - q
                        // 32 바이트 앞부분, 그리고 그보다 짧은 세그먼트를 위해 이 줄 길이의 앞부분을 봅니다.
                        let mutable tried = false
                        for len in [| AnchorBytes; (if lineLen < AnchorBytes then lineLen else 0) |] do
                            let mutable j = if len > 0 then candidates q len else -1
                            while not found && not tried && j >= 0 do
                                // pending < 0 이면 세그먼트 i 는 이미 pn 에서 안 맞았습니다.
                                if j >= i && anchorLen j = len && not (j = i && q = pn && pending < 0) && segOk j q then
                                    tried <- true
                                    if region rs q then
                                        found <- true
                                        i <- j
                                        pn <- q
                                        pending <- -1
                                    else
                                        failures <- failures + 1
                                        if failures > 8 then ok <- false
                                j <- anchorNext[j]
                    if not found then
                        q <- nextLine q
                        if float (q - rs) > maxChanged * float nlen then ok <- false
                if ok && not found then
                    // 끝까지 다시 맞출 자리가 없으면 나머지를 통째로 렉싱합니다.
                    if region rs nlen then
                        pn <- nlen
                        i <- n
                        pending <- -1
                    else
                        ok <- false
            // 바뀐 양이 전체 기준을 넘거나, 앞부분(64 KB 이상)을 보니 바뀐 비율이 기준을 넘으면 일찍 포기합니다.
            // 촘촘하게 바뀐 문서에서 맞추기에 시간을 버리지 않으려는 것입니다.
            if float changedBytes.Value > maxChanged * float nlen
               || (pn > 65536 && float changedBytes.Value > maxChanged * float pn) then
                ok <- false
        // old 가 먼저 끝났으면 new 의 나머지를 렉싱합니다(덧붙은 정의 또는 공백).
        if ok && pn < nlen then
            let rs = if pending >= 0 then pending else pn
            if not (region rs nlen) then ok <- false
        if ok then
            tokens.Add(Token.pack TokenKind.Eof nlen 0)
            ValueSome(struct (tokens, defs.ToArray(), matched.ToArray()))
        else
            tokens.Dispose()
            ValueNone

    /// 맞춘 new 정의 중 파싱이 필요한 것들을 그 자리에서 렉싱해 토큰 버퍼 끝에 붙입니다.
    /// 정의 하나는 중립 자리에서 시작하므로 따로 렉싱해도 문서 안에서와 토큰이 같습니다.
    let lexMatched (src: Source) (tokens: TokenBuffer) (defs: DefSpan[]) (changed: bool[]) =
        let todo = ResizeArray<int>()
        let mutable bytes = 0
        for k in 0 .. defs.Length - 1 do
            if changed[k] && defs[k].FirstToken = NoTokens then
                todo.Add k
                bytes <- bytes + (defs[k].ByteEnd - defs[k].ByteStart)
        if todo.Count > 0 then
            let parts = Array.zeroCreate<TokenBuffer> todo.Count
            let errors = Array.zeroCreate<exn> todo.Count
            let lexOne (x: int) =
                let d = defs[todo[x]]
                try
                    parts[x] <- Lexer.tokenizeRange src d.ByteStart d.ByteEnd
                with e ->
                    errors[x] <- e
            // 바뀐 정의가 많으면(촘촘한 변경) 동시에 렉싱합니다.
            if bytes >= ParallelLexBytes then Parallel.For(0, todo.Count, lexOne) |> ignore
            else for x in 0 .. todo.Count - 1 do lexOne x
            // 문서 순서로 가장 앞 오류를 원래 예외로 냅니다(전체 경로와 같은 순서).
            match errors |> Array.tryFind (fun e -> not (isNull e)) with
            | Some e ->
                for t in parts do
                    if not (obj.ReferenceEquals(t, null)) then t.Dispose()
                ExceptionDispatchInfo.Capture(e).Throw()
            | None -> ()
            for x in 0 .. todo.Count - 1 do
                let k = todo[x]
                let t = parts[x]
                let offset = tokens.Count
                tokens.AddRange(t, t.Count)
                defs[k] <- { defs[k] with FirstToken = offset; EndToken = offset + t.Count - 1 }
                t.Dispose()

    /// 토큰이 없는 정의 중 파싱할 것들에 토큰을 붙입니다. 바뀐 바이트가 문서의 1/4 을 넘으면(촘촘한 변경)
    /// 정의마다 따로 렉싱하는 대신 문서 전체를 조각 병렬로 한 번에 렉싱·훑고, 같은 순서·같은 바이트 위치의
    /// 정의끼리 짝지어 토큰 범위를 옮겨 붙입니다(짝이 안 맞으면 정의별 렉싱으로 돌아감).
    let attachTokens (skim: Skim) (chunkSize: int) (src: Source) (interner: Interner) (tokens: TokenBuffer) (defs: DefSpan[]) (changed: bool[]) =
        let mutable bytes = 0
        for k in 0 .. defs.Length - 1 do
            if changed[k] && defs[k].FirstToken = NoTokens then bytes <- bytes + (defs[k].ByteEnd - defs[k].ByteStart)
        let mutable done' = false
        // 통째로 렉싱하다 오류가 나면(바뀌지 않은 정의 본문의 오류 등) 정의별 렉싱으로 돌아갑니다. 기본 모드는
        // 바뀌지 않은 정의의 본문을 검사하지 않으므로, 문서 크기·변경 밀도와 상관없이 같은 동작이 되게 합니다.
        let whole =
            if bytes * 4 > src.Length && tokens.Count = 0 then
                try
                    ValueSome(prepareDefsWith Environment.ProcessorCount skim chunkSize src interner)
                with _ ->
                    ValueNone
            else
                ValueNone
        match whole with
        | ValueSome(struct (full, fullDefs)) ->
            let same =
                fullDefs.Length = defs.Length
                && Array.forall2 (fun (a: DefSpan) (b: DefSpan) -> a.ByteStart = b.ByteStart && a.ByteEnd = b.ByteEnd) fullDefs defs
            if same then
                tokens.AddRange(full, full.Count)
                for k in 0 .. defs.Length - 1 do
                    defs[k] <- { defs[k] with FirstToken = fullDefs[k].FirstToken; EndToken = fullDefs[k].EndToken }
                done' <- true
            full.Dispose()
        | ValueNone -> ()
        if not done' then lexMatched src tokens defs changed

    // ---- 머리 모드 준비 ------------------------------------------------------------

    let private noTokens (ds: DefSpan[]) =
        for k in 0 .. ds.Length - 1 do
            ds[k] <- { ds[k] with FirstToken = NoTokens; EndToken = NoTokens }
        ds

    let private headerDefsSeq (skim: Skim) (src: Source) (interner: Interner) =
        use t = Lexer.tokenizeHeadersRange src 0 src.Length
        noTokens (skim src t interner)

    /// 머리 모드로 정의 경계와 키만 찾습니다(본문은 건너뜀). 정의는 모두 NoTokens 이고, 파싱이 필요한
    /// 정의만 나중에 lexMatched 가 통째로 렉싱합니다. 큰 문서는 조각마다 동시에 하고, 조각 추측이
    /// 틀리면 순차로 다시 합니다. 오류는 그대로 던지며, 부르는 쪽은 전체 경로로 넘어갑니다.
    let prepareHeaders (maxChunks: int) (skim: Skim) (chunkSize: int) (src: Source) (interner: Interner) : DefSpan[] =
        let chunks = min (max 1 maxChunks) (src.Length / chunkSize)
        if chunks < 2 then
            headerDefsSeq skim src interner
        else
            let bounds = boundaries src chunks
            let n = bounds.Length - 1
            let defs = Array.zeroCreate<DefSpan[]> n
            let mutable failed = 0
            Parallel.For(
                0,
                n,
                fun k ->
                    try
                        use t = Lexer.tokenizeHeadersRange src bounds[k] bounds[k + 1]
                        defs[k] <- skim src t interner
                    with _ ->
                        Threading.Interlocked.Exchange(&failed, 1) |> ignore
            )
            |> ignore
            if failed <> 0 then headerDefsSeq skim src interner
            else noTokens (Array.concat defs)

    let sameGroup (matchedOld: int[]) (oldSrc: Source) (oldDefs: DefSpan[]) (oldNext: int[]) (oa: int) (newSrc: Source) (newDefs: DefSpan[]) (newNext: int[]) (nb: int) =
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
                // 맞추기로 old 정의 i 와 바이트가 같다고 이미 확인한 정의는 memcmp 를 다시 하지 않습니다.
                (not (isNull matchedOld) && matchedOld[j] = i && a.Kind = kind)
                || a.IsExtension = b.IsExtension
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

    let markGroup (changed: bool[]) (next: int[]) (head: int) =
        let mutable i = head
        while i >= 0 do
            changed[i] <- true
            i <- next[i]

    let ranges (defs: DefSpan[]) (changed: bool[]) =
        let r = ResizeArray<struct (int * int)>()
        for i in 0 .. defs.Length - 1 do
            if changed[i] then r.Add(struct (defs[i].FirstToken, defs[i].EndToken))
        r.ToArray()

    type Plan<'Doc> =
        { Skim: Skim
          /// 인터너, 원본, 토큰, 파싱할 토큰 범위들, 정의 키 테이블 → 문서
          Parse: Interner -> Source -> TokenBuffer -> struct (int * int)[] -> KeyMap -> 'Doc
          /// 다른 인터너로 파싱한 문서의 id 를 이 인터너 id 로 옮깁니다.
          Remap: 'Doc -> Interner -> 'Doc
          Diff: 'Doc -> 'Doc -> DiffResult }

    /// 병렬화 기준을 정해 diff 합니다. 테스트가 작은 입력으로 모든 경로(조각 나누기, 맞추기, 동시 파싱)를 타게 할 때 씁니다.
    /// alignMaxChanged 가 0 이하이면 맞추기를 쓰지 않고 두 문서를 모두 통째로 준비합니다.
    /// headers 가 참이면 먼저 머리 모드로 두 문서의 정의 경계·키만 찾고, 실패하면 아래 경로로 넘어갑니다.
    let run (plan: Plan<'Doc>) (chunkSize: int) (parallelThreshold: int) (parallelParseTokens: int) (headers: bool) (alignMaxChanged: float) (oldSrc: Source) (newSrc: Source) : DiffResult =
        let prepare = prepare plan.Skim chunkSize
        let trace = Trace
        let sw = if isNull trace then null else Diagnostics.Stopwatch.StartNew()
        let lap (label: string) = if not (isNull trace) then trace.Invoke(label, sw.Elapsed.TotalMilliseconds)
        let it = Interner()
        // 머리 모드: 본문을 건너뛰어 두 문서의 정의 경계·키만 싸게 얻습니다. 어떤 오류든 나면 ValueNone 이고,
        // 아래의 전체 경로가 원래 렉서·훑기로 다시 해서 원래 오류 메시지를 냅니다.
        // 빠른 경로: old 는 머리 모드로 정의 경계·키만 얻고(본문은 건너뜀), new 는 그 경계에 맞춰 바뀐 구간만
        // 렉싱합니다. 맞추기를 포기하면 new 도 머리 모드로 준비합니다. 어떤 오류든 나면 ValueNone 이고,
        // 아래의 전체 경로가 원래 렉서·훑기로 다시 해서 원래 오류 메시지를 냅니다.
        // 맞추기를 포기할 만큼 촘촘하게 바뀌었으면, 아래 전체 경로에서도 맞추기를 건너뛰고 두 문서를 동시에 렉싱합니다.
        let alignGaveUp = ref false
        let fast =
            if not headers then
                ValueNone
            else
                let cores = if oldSrc.Length + newSrc.Length >= parallelThreshold then Environment.ProcessorCount else 1
                try
                    let od = prepareHeaders cores plan.Skim chunkSize oldSrc it
                    lap "prepare old (headers)"
                    let aligned = if alignMaxChanged > 0.0 then alignNew plan.Skim oldSrc od newSrc it alignMaxChanged else ValueNone
                    match aligned with
                    | ValueSome(struct (nt, nd, m)) ->
                        lap "align new"
                        ValueSome(struct (struct (new TokenBuffer(1024), od, KeyMap od), struct (nt, nd, KeyMap nd), m))
                    | ValueNone when alignMaxChanged > 0.0 ->
                        // 촘촘한 변경: 바뀐 정의를 어차피 거의 다 렉싱해야 하므로 두 문서를 통째로 동시에 렉싱하는
                        // 아래 경로가 더 빠릅니다.
                        lap "align new (gave up)"
                        alignGaveUp.Value <- true
                        ValueNone
                    | ValueNone ->
                        let nd = prepareHeaders cores plan.Skim chunkSize newSrc it
                        lap "prepare new (headers)"
                        ValueSome(struct (struct (new TokenBuffer(1024), od, KeyMap od), struct (new TokenBuffer(1024), nd, KeyMap nd), null))
                with _ ->
                    ValueNone
        /// 준비된 두 문서로 묶음 비교 → 토큰 붙이기 → 바뀐 정의 파싱 → diff 를 합니다. 토큰 버퍼는 여기서 돌려줍니다.
        let finish (struct (struct (oldTokens: TokenBuffer, oldDefs: DefSpan[], oldMap: KeyMap), struct (newTokens: TokenBuffer, newDefs: DefSpan[], newMap: KeyMap), matchedOld: int[])) : DiffResult =
            lap "prepare (lex + skim + key map)"
            try
                let oldChanged = Array.zeroCreate<bool> oldDefs.Length
                let newChanged = Array.zeroCreate<bool> newDefs.Length
                let compareSlot (slot: int) =
                    let oh = oldMap.HeadAt slot
                    if oh >= 0 then
                        let key = oldMap.KeyAt slot
                        let nh = newMap.Find key
                        if nh < 0 then
                            markGroup oldChanged oldMap.Next oh
                        elif key = Skim.AlwaysParseKey || not (sameGroup matchedOld oldSrc oldDefs oldMap.Next oh newSrc newDefs newMap.Next nh) then
                            markGroup oldChanged oldMap.Next oh
                            markGroup newChanged newMap.Next nh
                // 맞춘 정보가 없고 문서가 크면 memcmp 가 많으므로 슬롯을 나눠 동시에 비교합니다.
                // 묶음끼리는 정의가 겹치지 않아 changed 배열의 서로 다른 칸만 씁니다.
                if isNull matchedOld && oldSrc.Length >= ParallelLexBytes then
                    let parts = Environment.ProcessorCount
                    let per = (oldMap.Capacity + parts - 1) / parts
                    Parallel.For(0, parts, fun c -> for slot in c * per .. min oldMap.Capacity ((c + 1) * per) - 1 do compareSlot slot) |> ignore
                else
                    for slot in 0 .. oldMap.Capacity - 1 do
                        compareSlot slot
                for slot in 0 .. newMap.Capacity - 1 do
                    let nh = newMap.HeadAt slot
                    if nh >= 0 && oldMap.Find(newMap.KeyAt slot) < 0 then markGroup newChanged newMap.Next nh
                lap "compare groups"
                // 토큰이 없는 정의(맞춘 정의, 머리 모드 정의) 중 파싱할 것만 렉싱합니다.
                attachTokens plan.Skim chunkSize oldSrc it oldTokens oldDefs oldChanged
                attachTokens plan.Skim chunkSize newSrc it newTokens newDefs newChanged
                if oldTokens.Count = 0 then oldTokens.Add(Token.pack TokenKind.Eof oldSrc.Length 0)
                if newTokens.Count = 0 then newTokens.Add(Token.pack TokenKind.Eof newSrc.Length 0)
                lap "lex changed"
                let oldRanges = ranges oldDefs oldChanged
                let newRanges = ranges newDefs newChanged
                let parseOld () = plan.Parse it oldSrc oldTokens oldRanges oldMap
                // 바뀐 부분이 크면 new 쪽을 다른 스레드에서 따로 인터너를 써서 파싱하고 id 를 옮깁니다.
                let tokenCount (rs: struct (int * int)[]) = rs |> Array.sumBy (fun struct (s, e) -> e - s)
                if tokenCount oldRanges + tokenCount newRanges >= parallelParseTokens then
                    let task =
                        Task.Run(fun () -> plan.Parse (Interner()) newSrc newTokens newRanges newMap)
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
                    | Ok a, Ok b ->
                        lap "parse changed (parallel)"
                        let b = plan.Remap b it
                        lap "remap"
                        let r = plan.Diff a b
                        lap "diff"
                        r
                    | Error e, _
                    | _, Error e ->
                        ExceptionDispatchInfo.Capture(e).Throw()
                        Unchecked.defaultof<_>
                else
                    let a = parseOld ()
                    let b = plan.Parse it newSrc newTokens newRanges newMap
                    lap "parse changed"
                    let r = plan.Diff a b
                    lap "diff"
                    r
            finally
                oldTokens.Dispose()
                newTokens.Dispose()

        /// 전체 경로: 원래 렉서·훑기로 두 문서를 준비합니다(맞추기가 켜져 있고 포기하지 않았으면 old 통째 + new 맞추기).
        let fullPrepare () =
            if alignMaxChanged > 0.0 && not alignGaveUp.Value then
                // old 만 통째로(코어를 전부 써서) 준비하고, new 는 old 에 맞추며 바뀐 구간만 렉싱합니다.
                let struct (ot, od) = prepareDefsWith Environment.ProcessorCount plan.Skim chunkSize oldSrc it
                let a = struct (ot, od, KeyMap od)
                lap "prepare old"
                match alignNew plan.Skim oldSrc od newSrc it alignMaxChanged with
                | ValueSome(struct (nt, nd, m)) ->
                    lap "align new"
                    struct (a, struct (nt, nd, KeyMap nd), m)
                | ValueNone ->
                    lap "align new (gave up)"
                    let b =
                        try
                            let struct (nt, nd) = prepareDefsWith Environment.ProcessorCount plan.Skim chunkSize newSrc it
                            struct (nt, nd, KeyMap nd)
                        with _ ->
                            ot.Dispose()
                            reraise ()
                    struct (a, b, null)
            elif oldSrc.Length + newSrc.Length >= parallelThreshold then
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
                | Ok b -> struct (a, b, null)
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
                struct (a, b, null)

        /// 머리 모드로 두 문서를 준비합니다(맞추기 없이). 통째 경로가 바뀌지 않은 정의 본문의 오류로 실패했을 때,
        /// 기본 모드의 동작(그런 본문은 검사하지 않음)을 변경 밀도와 상관없이 지키려고 다시 시도할 때 씁니다.
        let headersPrepare () =
            let cores = if oldSrc.Length + newSrc.Length >= parallelThreshold then Environment.ProcessorCount else 1
            let od = prepareHeaders cores plan.Skim chunkSize oldSrc it
            let nd = prepareHeaders cores plan.Skim chunkSize newSrc it
            struct (struct (new TokenBuffer(1024), od, KeyMap od), struct (new TokenBuffer(1024), nd, KeyMap nd), (null: int[]))

        match fast with
        | ValueSome r -> finish r
        | ValueNone when headers && alignGaveUp.Value ->
            // 촘촘한 변경: 두 문서를 통째로 동시에 렉싱하는 쪽이 빠릅니다. 실패하면(바뀌지 않은 정의 본문의 오류 등)
            // 머리 모드로 다시 해서 기본 모드의 동작을 지킵니다. 머리 모드 준비마저 실패하면 원래 오류를 냅니다.
            try
                finish (fullPrepare ())
            with original ->
                let prepared =
                    try
                        ValueSome(headersPrepare ())
                    with _ ->
                        ValueNone
                match prepared with
                | ValueSome r -> finish r
                | ValueNone ->
                    ExceptionDispatchInfo.Capture(original).Throw()
                    Unchecked.defaultof<_>
        | ValueNone -> finish (fullPrepare ())
