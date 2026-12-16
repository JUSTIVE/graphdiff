namespace GraphDiff.Core

open System
open System.Numerics
open System.Text
open System.Runtime.CompilerServices

/// 미리 넣어 두는 이름들의 고정 id 입니다. 파서는 키워드를 문자열 대신 id 로 비교합니다.
module Kw =
    let All =
        [| "query"; "mutation"; "subscription"; "fragment"; "on"
           "schema"; "scalar"; "type"; "interface"; "union"; "enum"; "input"; "directive"
           "extend"; "implements"; "repeatable"; "deprecated"; "reason"
           "true"; "false"; "null"; "Query"; "Mutation"; "Subscription"
           // 디렉티브 위치. LocationBase 부터 순서대로 비트 0..18 입니다.
           "QUERY"; "MUTATION"; "SUBSCRIPTION"; "FIELD"; "FRAGMENT_DEFINITION"; "FRAGMENT_SPREAD"
           "INLINE_FRAGMENT"; "VARIABLE_DEFINITION"; "SCHEMA"; "SCALAR"; "OBJECT"; "FIELD_DEFINITION"
           "ARGUMENT_DEFINITION"; "INTERFACE"; "UNION"; "ENUM"; "ENUM_VALUE"; "INPUT_OBJECT"
           "INPUT_FIELD_DEFINITION" |]

    [<Literal>]
    let Query = 0
    [<Literal>]
    let Mutation = 1
    [<Literal>]
    let Subscription = 2
    [<Literal>]
    let Fragment = 3
    [<Literal>]
    let On = 4
    [<Literal>]
    let Schema = 5
    [<Literal>]
    let Scalar = 6
    [<Literal>]
    let Type = 7
    [<Literal>]
    let Interface = 8
    [<Literal>]
    let Union = 9
    [<Literal>]
    let Enum = 10
    [<Literal>]
    let Input = 11
    [<Literal>]
    let Directive = 12
    [<Literal>]
    let Extend = 13
    [<Literal>]
    let Implements = 14
    [<Literal>]
    let Repeatable = 15
    [<Literal>]
    let Deprecated = 16
    [<Literal>]
    let Reason = 17
    [<Literal>]
    let QueryType = 21
    [<Literal>]
    let MutationType = 22
    [<Literal>]
    let SubscriptionType = 23
    [<Literal>]
    let LocationBase = 24
    [<Literal>]
    let LocationCount = 19

/// 이름·정규화한 값을 int id 로 바꾸는 열린 주소법 해시 테이블입니다.
///
/// 바이트는 한 아레나에 이어 붙이고, id 마다 (offset:32 | length:32) 를 uint64 하나로 담습니다.
/// 두 문서를 비교할 때는 같은 인터너를 써야 id 끼리 비교할 수 있습니다. 스레드 안전하지 않습니다.
[<Sealed; AllowNullLiteral>]
type Interner() =
    let mutable arena: byte[] = Array.zeroCreate 16384
    let mutable arenaLen = 0
    let mutable spans: uint64[] = Array.zeroCreate 1024
    let mutable hashes: uint32[] = Array.zeroCreate 1024
    let mutable strings: string[] = null
    let mutable count = 0
    let mutable table: int[] = Array.create 2048 -1

    static let hash64 (buf: byte[]) (start: int) (len: int) : uint64 =
        let mutable h = 0x9E3779B97F4A7C15UL ^^^ uint64 len
        let mutable i = start
        let e = start + len
        while i + 8 <= e do
            let k = BitConverter.ToUInt64(buf, i)
            h <- BitOperations.RotateLeft(h ^^^ (k * 0xFF51AFD7ED558CCDUL), 29) * 0xC4CEB9FE1A85EC53UL
            i <- i + 8
        let mutable tail = 0UL
        let mutable sh = 0
        while i < e do
            tail <- tail ||| (uint64 buf[i] <<< sh)
            sh <- sh + 8
            i <- i + 1
        h <- h ^^^ (tail * 0xFF51AFD7ED558CCDUL)
        h <- h ^^^ (h >>> 33)
        h <- h * 0xFF51AFD7ED558CCDUL
        h <- h ^^^ (h >>> 33)
        h

    static let hash (buf: byte[]) (start: int) (len: int) : uint32 = uint32 (hash64 buf start len)

    let same (id: int) (buf: byte[]) (start: int) (len: int) =
        let s = spans[id]
        int (s >>> 32) = len
        && MemoryExtensions.SequenceEqual(ReadOnlySpan<byte>(arena, int (uint32 s), len), ReadOnlySpan<byte>(buf, start, len))

    let rehash () =
        let next = Array.create (table.Length * 2) -1
        let mask = next.Length - 1
        for id in 0 .. count - 1 do
            let mutable slot = int (hashes[id] &&& uint32 mask)
            while next[slot] >= 0 do
                slot <- (slot + 1) &&& mask
            next[slot] <- id
        table <- next

    let add (slot: int) (h: uint32) (buf: byte[]) (start: int) (len: int) =
        // 끝에 16바이트 여유를 둬 InternPadded 가 8바이트 단위로 넘겨 읽어도 되게 합니다.
        if arenaLen + len + 16 > arena.Length then
            let next = Array.zeroCreate (max (arena.Length * 2) (arenaLen + len + 16))
            Buffer.BlockCopy(arena, 0, next, 0, arenaLen)
            arena <- next
        Buffer.BlockCopy(buf, start, arena, arenaLen, len)
        if count = spans.Length then
            let n = spans.Length * 2
            let s = Array.zeroCreate n
            Array.Copy(spans, s, count)
            spans <- s
            let hs = Array.zeroCreate n
            Array.Copy(hashes, hs, count)
            hashes <- hs
        let id = count
        spans[id] <- uint64 (uint32 arenaLen) ||| (uint64 len <<< 32)
        hashes[id] <- h
        arenaLen <- arenaLen + len
        table[slot] <- id
        count <- count + 1
        if count * 2 > table.Length then rehash ()
        id

    let intern (buf: byte[]) (start: int) (len: int) =
        let h = hash buf start len
        let mask = table.Length - 1
        let mutable slot = int (h &&& uint32 mask)
        let mutable result = -1
        while result < 0 do
            let id = table[slot]
            if id < 0 then result <- add slot h buf start len
            elif hashes[id] = h && same id buf start len then result <- id
            else slot <- (slot + 1) &&& mask
        result

    do
        for kw in Kw.All do
            let b = Encoding.UTF8.GetBytes kw
            intern b 0 b.Length |> ignore

    member _.Count = count

    /// buf 가 [start, start + len + 16) 까지 읽어도 되는 버퍼(Source 의 패딩)일 때 쓰는 빠른 경로입니다.
    ///
    /// 16바이트 이하 이름은 8바이트 읽기 두 번으로 해시하고 비교합니다(바이트 루프·SequenceEqual 호출 없음).
    /// 해시 값은 Intern 과 같으므로 같은 테이블을 함께 씁니다.
    member _.InternPadded(buf: byte[], start: int, len: int) =
        if len > 16 || len = 0 then
            intern buf start len
        else
            let inline mask (n: int) = if n >= 8 then UInt64.MaxValue else (1UL <<< (8 * n)) - 1UL
            let lo = Unsafe.ReadUnaligned<uint64>(&buf[start]) &&& mask len
            let hi = if len > 8 then Unsafe.ReadUnaligned<uint64>(&buf[start + 8]) &&& mask (len - 8) else 0UL
            // hash64 를 len <= 16 에 맞게 펼친 것입니다.
            let mutable h = 0x9E3779B97F4A7C15UL ^^^ uint64 len
            let mutable tail = lo
            if len >= 8 then
                h <- BitOperations.RotateLeft(h ^^^ (lo * 0xFF51AFD7ED558CCDUL), 29) * 0xC4CEB9FE1A85EC53UL
                tail <- hi
                if len = 16 then
                    h <- BitOperations.RotateLeft(h ^^^ (hi * 0xFF51AFD7ED558CCDUL), 29) * 0xC4CEB9FE1A85EC53UL
                    tail <- 0UL
            h <- h ^^^ (tail * 0xFF51AFD7ED558CCDUL)
            h <- h ^^^ (h >>> 33)
            h <- h * 0xFF51AFD7ED558CCDUL
            h <- h ^^^ (h >>> 33)
            let h32 = uint32 h
            let mask32 = table.Length - 1
            let mutable slot = int (h32 &&& uint32 mask32)
            let mutable result = -1
            while result < 0 do
                let id = table[slot]
                if id < 0 then
                    result <- add slot h32 buf start len
                elif hashes[id] = h32 && int (spans[id] >>> 32) = len then
                    let off = int (uint32 spans[id])
                    let alo = Unsafe.ReadUnaligned<uint64>(&arena[off]) &&& mask len
                    let ahi = if len > 8 then Unsafe.ReadUnaligned<uint64>(&arena[off + 8]) &&& mask (len - 8) else 0UL
                    if alo = lo && ahi = hi then result <- id else slot <- (slot + 1) &&& mask32
                else
                    slot <- (slot + 1) &&& mask32
            result

    /// 바이트열의 64비트 해시입니다. 0 이 나오지 않게 1 로 바꿉니다(0 은 "없음" 표시).
    static member Hash64(buf: byte[], start: int, len: int) =
        let h = hash64 buf start len
        if h = 0UL then 1UL else h

    member _.Intern(buf: byte[], start: int, len: int) = intern buf start len

    member _.Intern(text: string) =
        let b = Encoding.UTF8.GetBytes text
        intern b 0 b.Length

    /// id 의 바이트가 buf[start..start+len) 와 같은지 봅니다. 해시를 계산하지 않습니다.
    member _.Matches(id: int, buf: byte[], start: int, len: int) = same id buf start len

    /// 다른 인터너의 id 를 이 인터너의 id 로 옮깁니다(같은 바이트면 같은 id).
    member _.InternFrom(other: Interner, id: int) =
        let struct (arr, off, len) = other.Raw id
        intern arr off len

    member internal _.Raw(id: int) : struct (byte[] * int * int) =
        let s = spans[id]
        struct (arena, int (uint32 s), int (s >>> 32))

    member _.GetBytes(id: int) =
        let s = spans[id]
        ReadOnlySpan<byte>(arena, int (uint32 s), int (s >>> 32))

    member _.GetString(id: int) =
        if id < 0 then
            null
        else
            if isNull strings || strings.Length < count then
                let next = Array.zeroCreate (max 64 spans.Length)
                if not (isNull strings) then Array.Copy(strings, next, strings.Length)
                strings <- next
            match strings[id] with
            | null ->
                let s = spans[id]
                let str = Encoding.UTF8.GetString(arena, int (uint32 s), int (s >>> 32))
                strings[id] <- str
                str
            | str -> str
