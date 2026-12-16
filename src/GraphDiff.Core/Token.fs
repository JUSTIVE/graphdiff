namespace GraphDiff.Core

open System
open System.Buffers

type TokenKind =
    | Eof = 0uy
    | Bang = 1uy
    | Dollar = 2uy
    | Amp = 3uy
    | ParenL = 4uy
    | ParenR = 5uy
    | Spread = 6uy
    | Colon = 7uy
    | Equals = 8uy
    | At = 9uy
    | BracketL = 10uy
    | BracketR = 11uy
    | BraceL = 12uy
    | Pipe = 13uy
    | BraceR = 14uy
    | Name = 15uy
    | Int = 16uy
    | Float = 17uy
    | String = 18uy
    | BlockString = 19uy
    /// 머리 모드 렉서가 맨 바깥 `{ … }` 본문 하나를 통째로 나타내는 토큰입니다(내용은 렉싱하지 않음).
    | Body = 20uy

/// 토큰 하나를 uint64 하나에 담습니다.
///
/// ```
/// 63      56 55                    32 31                              0
/// +---------+------------------------+--------------------------------+
/// |  kind   |   length (24 bits)     |        start offset (32 bits)  |
/// +---------+------------------------+--------------------------------+
/// ```
///
/// 토큰 배열이 객체 배열이 아니라 uint64 배열이 되므로 GC 가 훑을 참조가 없고,
/// 캐시 줄 하나(64바이트)에 토큰 8개가 들어갑니다.
module Token =
    [<Literal>]
    let MaxLength = 0xFFFFFF

    let inline pack (kind: TokenKind) (start: int) (length: int) : uint64 =
        uint64 (uint32 start) ||| (uint64 length <<< 32) ||| (uint64 (byte kind) <<< 56)

    let inline start (t: uint64) = int (uint32 t)
    let inline length (t: uint64) = int ((t >>> 32) &&& 0xFFFFFFUL)
    let inline kind (t: uint64) : TokenKind = LanguagePrimitives.EnumOfValue(byte (t >>> 56))

    let describe (k: TokenKind) =
        match k with
        | TokenKind.Eof -> "end of input"
        | TokenKind.Bang -> "'!'"
        | TokenKind.Dollar -> "'$'"
        | TokenKind.Amp -> "'&'"
        | TokenKind.ParenL -> "'('"
        | TokenKind.ParenR -> "')'"
        | TokenKind.Spread -> "'...'"
        | TokenKind.Colon -> "':'"
        | TokenKind.Equals -> "'='"
        | TokenKind.At -> "'@'"
        | TokenKind.BracketL -> "'['"
        | TokenKind.BracketR -> "']'"
        | TokenKind.BraceL -> "'{'"
        | TokenKind.Pipe -> "'|'"
        | TokenKind.BraceR -> "'}'"
        | TokenKind.Name -> "name"
        | TokenKind.Int -> "integer"
        | TokenKind.Float -> "float"
        | TokenKind.String -> "string"
        | TokenKind.BlockString -> "block string"
        | TokenKind.Body -> "'{ … }'"
        | _ -> "token"

/// 늘어나는 uint64 토큰 배열입니다. 마지막 토큰은 항상 Eof 입니다.
///
/// 배열은 ArrayPool 에서 빌립니다. 큰 입력이면 수 MB 라 매번 새로 할당하면 LOH 할당과
/// Gen2 GC 가 렉싱 시간만큼 듭니다. 다 쓰면 Dispose 해서 돌려주세요(안 해도 GC 가 거둡니다).
[<Sealed>]
type TokenBuffer(capacity: int) =
    let mutable items: uint64[] = ArrayPool<uint64>.Shared.Rent(max 64 capacity)
    let mutable count = 0

    member _.Count = count
    /// 내부 배열입니다. Count 뒤의 칸은 쓰레기 값입니다.
    member _.Items = items
    member _.Item(i: int) = items[i]

    member _.Add(token: uint64) =
        if count = items.Length then
            let next = ArrayPool<uint64>.Shared.Rent(items.Length * 2)
            Array.Copy(items, next, count)
            ArrayPool<uint64>.Shared.Return items
            items <- next
        items[count] <- token
        count <- count + 1

    /// 다른 버퍼의 앞 n 개 토큰을 이어 붙입니다.
    member _.AddRange(other: TokenBuffer, n: int) =
        if count + n > items.Length then
            let next = ArrayPool<uint64>.Shared.Rent(max (items.Length * 2) (count + n))
            Array.Copy(items, next, count)
            ArrayPool<uint64>.Shared.Return items
            items <- next
        Array.Copy(other.Items, 0, items, count, n)
        count <- count + n

    member _.AsSpan() = ReadOnlySpan<uint64>(items, 0, count)
    member _.ToArray() = Array.sub items 0 count

    member _.Dispose() =
        if items.Length > 0 then
            ArrayPool<uint64>.Shared.Return items
            items <- Array.Empty()
            count <- 0

    interface IDisposable with
        member t.Dispose() = t.Dispose()
