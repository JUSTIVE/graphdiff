namespace GraphDiff.Core

open System
open System.Text

/// 값·디렉티브를 정규화한 바이트로 모으는 버퍼입니다.
///
/// 쉼표·공백·주석은 토큰이 아니므로 버리고, 이름처럼 붙으면 뜻이 바뀌는 토큰 사이에만
/// 공백 한 칸을 넣습니다. `{a: 1, b: [1, 2]}` 와 `{ a:1 b:[1 2] }` 는 같은 바이트가 되고,
/// 인터너에 넣으면 같은 id 가 되어 기본값 비교가 int 비교 한 번이 됩니다.
[<Sealed>]
type internal ByteBuilder() =
    let mutable buf: byte[] = Array.zeroCreate 256
    let mutable len = 0
    let mutable lastWordy = false

    let ensure (extra: int) =
        if len + extra > buf.Length then
            let next = Array.zeroCreate (max (buf.Length * 2) (len + extra))
            Buffer.BlockCopy(buf, 0, next, 0, len)
            buf <- next

    member _.Buffer = buf
    member _.Length = len

    member _.Clear() =
        len <- 0
        lastWordy <- false

    member _.AppendBytes(src: ReadOnlySpan<byte>) =
        ensure src.Length
        src.CopyTo(Span<byte>(buf, len, src.Length))
        len <- len + src.Length
        lastWordy <- true

    member _.AppendRaw(src: byte[], start: int, count: int) =
        ensure count
        Buffer.BlockCopy(src, start, buf, len, count)
        len <- len + count

    member _.AppendByte(b: byte) =
        ensure 1
        buf[len] <- b
        len <- len + 1

    member _.AppendToken(src: byte[], tok: uint64) =
        let k = Token.kind tok
        let wordy = k >= TokenKind.Name
        let s = Token.start tok
        let l = Token.length tok
        ensure (l + 1)
        if wordy && lastWordy then
            buf[len] <- 32uy
            len <- len + 1
        Buffer.BlockCopy(src, s, buf, len, l)
        len <- len + l
        lastWordy <- wordy

/// 파서 공용 커서입니다. 토큰 배열 위를 앞으로만 움직입니다.
[<Sealed>]
type internal Cursor(src: Source, tokens: TokenBuffer, interner: Interner) =
    let items = tokens.Items
    let last = tokens.Count - 1
    let bytes = src.Bytes
    let canon = ByteBuilder()
    let scratch = ByteBuilder()
    let lines = ResizeArray<struct (int * int)>()
    let mutable i = 0

    let isBlank (s: int) (e: int) =
        let mutable k = s
        while k < e && (bytes[k] = 32uy || bytes[k] = 9uy) do
            k <- k + 1
        k = e

    /// GraphQL 명세의 BlockStringValue 를 바이트 위에서 바로 합니다(문자열을 만들지 않음).
    /// 줄 나누기는 IndexOfAny 로 벡터화돼 있습니다.
    let dedentInto (b: ByteBuilder) (start: int) (len: int) =
        lines.Clear()
        let e = start + len
        let mutable ls = start
        let mutable fin = false
        while not fin do
            let rel = MemoryExtensions.IndexOfAny(ReadOnlySpan<byte>(bytes, ls, e - ls), 10uy, 13uy)
            if rel < 0 then
                lines.Add(struct (ls, e))
                fin <- true
            else
                let le = ls + rel
                lines.Add(struct (ls, le))
                ls <- if bytes[le] = 13uy && le + 1 < e && bytes[le + 1] = 10uy then le + 2 else le + 1
                if ls >= e then
                    lines.Add(struct (e, e))
                    fin <- true
        let mutable common = Int32.MaxValue
        for k in 1 .. lines.Count - 1 do
            let struct (s, le) = lines[k]
            let mutable p = s
            while p < le && (bytes[p] = 32uy || bytes[p] = 9uy) do
                p <- p + 1
            let indent = p - s
            if p < le && indent < common then common <- indent
        if common <> Int32.MaxValue then
            for k in 1 .. lines.Count - 1 do
                let struct (s, le) = lines[k]
                lines[k] <- if le - s >= common then struct (s + common, le) else struct (le, le)
        let mutable first = 0
        let mutable last = lines.Count - 1
        while first <= last && (let struct (s, le) = lines[first] in isBlank s le) do
            first <- first + 1
        while last >= first && (let struct (s, le) = lines[last] in isBlank s le) do
            last <- last - 1
        for k in first .. last do
            if k > first then b.AppendByte 10uy
            let struct (s, le) = lines[k]
            let mutable p = s
            let mutable run = s
            while p < le do
                // \""" 는 """ 로 되돌립니다.
                if bytes[p] = 92uy && p + 3 < le + 1 && bytes[p + 1] = 34uy && bytes[p + 2] = 34uy && bytes[p + 3] = 34uy then
                    b.AppendRaw(bytes, run, p - run)
                    run <- p + 1
                    p <- p + 4
                else
                    p <- p + 1
            b.AppendRaw(bytes, run, le - run)

    member _.Source = src
    member _.Interner = interner
    member _.TokenCount = tokens.Count
    member _.Token = items[i]
    member _.Kind = Token.kind items[i]
    member _.KindAt(ahead: int) = Token.kind items[min last (i + ahead)]
    member _.Offset = Token.start items[i]

    member _.Advance() =
        if i < last then i <- i + 1

    member _.Index
        with get () = i
        and set v = i <- v

    member _.TokenAt(k: int) = items[k]
    member _.Bytes = bytes

    // ---- 건너뛰기(훑기용) -------------------------------------------------------
    // 아래는 값을 만들지 않고 문법만 확인하며 지나갑니다. 인터닝·할당이 없습니다.

    member c.SkipName() =
        if Token.kind items[i] <> TokenKind.Name then c.Fail($"Expected name, found {(c.Describe())}")
        i <- i + 1

    member c.SkipType(depth: int) =
        if c.Skip TokenKind.BracketL then
            if depth >= TypeRef.MaxListDepth then c.Fail "List type nesting is too deep"
            c.SkipType(depth + 1)
            c.Expect TokenKind.BracketR
        else
            c.SkipName()
        c.Skip TokenKind.Bang |> ignore

    member c.SkipValue() =
        match Token.kind items[i] with
        | TokenKind.BracketL ->
            i <- i + 1
            while Token.kind items[i] <> TokenKind.BracketR do
                if Token.kind items[i] = TokenKind.Eof then c.Fail "Unterminated list value"
                c.SkipValue()
            i <- i + 1
        | TokenKind.BraceL ->
            i <- i + 1
            while Token.kind items[i] <> TokenKind.BraceR do
                if Token.kind items[i] <> TokenKind.Name then c.Fail($"Expected object field name, found {(c.Describe())}")
                i <- i + 1
                c.Expect TokenKind.Colon
                c.SkipValue()
            i <- i + 1
        | TokenKind.Dollar ->
            i <- i + 1
            c.SkipName()
        | TokenKind.Name
        | TokenKind.Int
        | TokenKind.Float
        | TokenKind.String
        | TokenKind.BlockString -> i <- i + 1
        | _ -> c.Fail($"Expected value, found {(c.Describe())}")

    member c.SkipArguments() =
        if c.Skip TokenKind.ParenL then
            while Token.kind items[i] <> TokenKind.ParenR do
                if Token.kind items[i] <> TokenKind.Name then c.Fail($"Expected argument name, found {(c.Describe())}")
                i <- i + 1
                c.Expect TokenKind.Colon
                c.SkipValue()
            i <- i + 1

    member c.SkipDirectives() =
        while Token.kind items[i] = TokenKind.At do
            i <- i + 1
            c.SkipName()
            c.SkipArguments()

    member _.SkipDescription() =
        let k = Token.kind items[i]
        if k = TokenKind.String || k = TokenKind.BlockString then i <- i + 1

    member _.Describe() =
        let t = items[i]
        match Token.kind t with
        | TokenKind.Eof -> "end of input"
        | _ -> $"'{(src.Text(Token.start t, min 40 (Token.length t)))}'"

    member c.Fail<'T>(message: string) : 'T = raise (src.Error(message, Token.start items[i]))

    member c.Expect(k: TokenKind) =
        if Token.kind items[i] <> k then
            c.Fail($"Expected {(Token.describe k)}, found {(c.Describe())}")
        else
            i <- i + 1

    member _.Skip(k: TokenKind) =
        if Token.kind items[i] = k then
            i <- i + 1
            true
        else
            false

    member c.Name() : int =
        let t = items[i]
        if Token.kind t <> TokenKind.Name then
            c.Fail($"Expected name, found {(c.Describe())}")
        else
            i <- i + 1
            interner.InternPadded(bytes, Token.start t, Token.length t)

    member _.IsKeyword(id: int) =
        let t = items[i]
        Token.kind t = TokenKind.Name && interner.Matches(id, bytes, Token.start t, Token.length t)

    member c.ExpectKeyword(id: int) =
        if c.IsKeyword id then i <- i + 1
        else c.Fail($"Expected '{(interner.GetString id)}', found {(c.Describe())}")

    // ---- 타입 참조 -------------------------------------------------------------

    member private c.TypeLevel(depth: int) : struct (int * int * int) =
        if c.Skip TokenKind.BracketL then
            if depth >= TypeRef.MaxListDepth then c.Fail "List type nesting is too deep"
            let struct (name, d, bits) = c.TypeLevel(depth + 1)
            c.Expect TokenKind.BracketR
            let nn = if c.Skip TokenKind.Bang then 1 else 0
            struct (name, d + 1, (bits <<< 1) ||| nn)
        else
            let name = c.Name()
            let nn = if c.Skip TokenKind.Bang then 1 else 0
            struct (name, 0, nn)

    member c.Type() : TypeRef =
        let struct (name, depth, bits) = c.TypeLevel 0
        TypeRef.Create(name, depth, bits)

    // ---- 값 ---------------------------------------------------------------------

    member c.ValueInto(b: ByteBuilder) =
        let t = items[i]
        match Token.kind t with
        | TokenKind.BracketL ->
            b.AppendToken(bytes, t)
            i <- i + 1
            while Token.kind items[i] <> TokenKind.BracketR do
                if Token.kind items[i] = TokenKind.Eof then c.Fail "Unterminated list value"
                c.ValueInto b
            b.AppendToken(bytes, items[i])
            i <- i + 1
        | TokenKind.BraceL ->
            b.AppendToken(bytes, t)
            i <- i + 1
            while Token.kind items[i] <> TokenKind.BraceR do
                if Token.kind items[i] <> TokenKind.Name then c.Fail($"Expected object field name, found {(c.Describe())}")
                b.AppendToken(bytes, items[i])
                i <- i + 1
                if Token.kind items[i] <> TokenKind.Colon then c.Expect TokenKind.Colon
                b.AppendToken(bytes, items[i])
                i <- i + 1
                c.ValueInto b
            b.AppendToken(bytes, items[i])
            i <- i + 1
        | TokenKind.Dollar ->
            b.AppendToken(bytes, t)
            i <- i + 1
            if Token.kind items[i] <> TokenKind.Name then c.Fail "Expected variable name"
            b.AppendToken(bytes, items[i])
            i <- i + 1
        | TokenKind.Name
        | TokenKind.Int
        | TokenKind.Float
        | TokenKind.String
        | TokenKind.BlockString ->
            b.AppendToken(bytes, t)
            i <- i + 1
        | _ -> c.Fail($"Expected value, found {(c.Describe())}")

    /// 값 하나를 정규화해 인터너 id 로 돌려줍니다.
    member c.Value() : int =
        canon.Clear()
        c.ValueInto canon
        interner.Intern(canon.Buffer, 0, canon.Length)

    member c.ArgumentsInto(b: ByteBuilder) =
        b.AppendToken(bytes, items[i])
        i <- i + 1
        while Token.kind items[i] <> TokenKind.ParenR do
            if Token.kind items[i] <> TokenKind.Name then c.Fail($"Expected argument name, found {(c.Describe())}")
            b.AppendToken(bytes, items[i])
            i <- i + 1
            if Token.kind items[i] <> TokenKind.Colon then c.Expect TokenKind.Colon
            b.AppendToken(bytes, items[i])
            i <- i + 1
            c.ValueInto b
        b.AppendToken(bytes, items[i])
        i <- i + 1

    /// `(a: 1, b: $x)` 를 정규화한 id. 인자가 없으면 -1.
    member c.Arguments() : int =
        if Token.kind items[i] <> TokenKind.ParenL then
            -1
        else
            canon.Clear()
            c.ArgumentsInto canon
            interner.Intern(canon.Buffer, 0, canon.Length)

    /// 붙은 디렉티브들을 읽습니다.
    /// trackDeprecated 이면 `@deprecated` 는 정규화 문자열에서 빼고 (true, reason id) 로 따로 돌려줍니다.
    member c.Directives(trackDeprecated: bool) : struct (int * bool * int) =
        if Token.kind items[i] <> TokenKind.At then
            struct (-1, false, -1)
        else
            canon.Clear()
            let mutable any = false
            let mutable deprecated = false
            let mutable reason = -1
            while Token.kind items[i] = TokenKind.At do
                let atTok = items[i]
                i <- i + 1
                let nameTok = items[i]
                if Token.kind nameTok <> TokenKind.Name then c.Fail "Expected directive name"
                if trackDeprecated && interner.Matches(Kw.Deprecated, bytes, Token.start nameTok, Token.length nameTok) then
                    i <- i + 1
                    deprecated <- true
                    if c.Skip TokenKind.ParenL then
                        while Token.kind items[i] <> TokenKind.ParenR do
                            let isReason = c.IsKeyword Kw.Reason
                            c.Name() |> ignore
                            c.Expect TokenKind.Colon
                            scratch.Clear()
                            c.ValueInto scratch
                            if isReason then reason <- interner.Intern(scratch.Buffer, 0, scratch.Length)
                        i <- i + 1
                else
                    any <- true
                    canon.AppendToken(bytes, atTok)
                    canon.AppendToken(bytes, nameTok)
                    i <- i + 1
                    if Token.kind items[i] = TokenKind.ParenL then c.ArgumentsInto canon
            let id = if any then interner.Intern(canon.Buffer, 0, canon.Length) else -1
            struct (id, deprecated, reason)

    // ---- 설명 -------------------------------------------------------------------

    /// 설명 문자열이 있으면 읽어 64비트 해시를, 없으면 0 을 돌려줍니다.
    ///
    /// 설명은 바뀌었는지만 알면 되므로 바이트를 인터너에 복사하지 않고 해시 하나로 담습니다.
    /// 설명이 스키마 바이트의 대부분인 경우가 많아 할당이 크게 줄어듭니다.
    /// 블록 문자열은 들여쓰기를 걷어낸 값으로 해시합니다(포매터가 들여쓰기만 바꿔도 변경으로 잡지 않도록).
    member c.Description() : uint64 =
        let t = items[i]
        match Token.kind t with
        | TokenKind.String ->
            i <- i + 1
            Interner.Hash64(bytes, Token.start t + 1, Token.length t - 2)
        | TokenKind.BlockString ->
            i <- i + 1
            scratch.Clear()
            dedentInto scratch (Token.start t + 3) (Token.length t - 6)
            Interner.Hash64(scratch.Buffer, 0, scratch.Length)
        | _ -> 0UL
