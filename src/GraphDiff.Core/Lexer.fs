namespace GraphDiff.Core

#nowarn "9" // NativePtr: Source 패딩이 경계를 보장하므로 포인터로 벡터를 읽습니다.

open System.Numerics
open System.Runtime.Intrinsics
open System.Runtime.Intrinsics.Arm
open Microsoft.FSharp.NativeInterop

/// GraphQL 렉서입니다.
///
/// SIMD 경로는 simdjson 의 1단계처럼 64바이트 블록마다 두 비트마스크를 만듭니다.
///   - ws:   공백 문자(' ', '\t', '\n', '\r', ',')
///   - name: 이름 문자([A-Za-z0-9_])
/// 다음 토큰 시작은 `tzcnt(~ws >>> off)`, 이름 끝은 `tzcnt(~name >>> off)` 한 번으로 찾습니다.
/// 문자열·주석은 상태가 있어 마스크 대신 16바이트 벡터 비교로 다음 특수 문자까지 건너뜁니다.
///
/// 스칼라 경로(tokenizeScalar)는 같은 결과를 내는 바이트 단위 레퍼런스입니다.
/// 하드웨어 가속이 없을 때 쓰고, 테스트에서 SIMD 경로와 비교합니다.
module Lexer =
    let private punct: TokenKind[] =
        let t = Array.create 256 TokenKind.Eof
        t[int '!'] <- TokenKind.Bang
        t[int '$'] <- TokenKind.Dollar
        t[int '&'] <- TokenKind.Amp
        t[int '('] <- TokenKind.ParenL
        t[int ')'] <- TokenKind.ParenR
        t[int ':'] <- TokenKind.Colon
        t[int '='] <- TokenKind.Equals
        t[int '@'] <- TokenKind.At
        t[int '['] <- TokenKind.BracketL
        t[int ']'] <- TokenKind.BracketR
        t[int '{'] <- TokenKind.BraceL
        t[int '|'] <- TokenKind.Pipe
        t[int '}'] <- TokenKind.BraceR
        t

    let inline isWs (c: byte) = c = 32uy || c = 44uy || c = 10uy || c = 13uy || c = 9uy
    let inline isNameStart (c: byte) = ((c ||| 0x20uy) - 97uy) < 26uy || c = 95uy
    let inline isDigit (c: byte) = (c - 48uy) < 10uy
    let inline isNameChar (c: byte) = isNameStart c || isDigit c

    let inline private at (p: nativeptr<byte>) (i: int) = NativePtr.get p i

    // ---- 비트마스크 ------------------------------------------------------------

    /// 비교 결과 벡터 4개(바이트마다 0x00/0xFF)를 64비트 마스크 하나로 접습니다.
    ///
    /// x86 은 pmovmskb 한 명령이지만 ARM NEON 에는 movemask 가 없어 .NET 의
    /// ExtractMostSignificantBits 가 여러 명령으로 흉내 냅니다. ARM 에서는 simdjson 처럼
    /// 바이트마다 비트 가중치(1,2,4..128)를 AND 하고 addp 세 번으로 64바이트를 한꺼번에 접습니다.
    let inline private mask64 (h0: Vector128<byte>) (h1: Vector128<byte>) (h2: Vector128<byte>) (h3: Vector128<byte>) : uint64 =
        if AdvSimd.Arm64.IsSupported then
            let w = Vector128.Create(1uy, 2uy, 4uy, 8uy, 16uy, 32uy, 64uy, 128uy, 1uy, 2uy, 4uy, 8uy, 16uy, 32uy, 64uy, 128uy)
            let s0 = AdvSimd.Arm64.AddPairwise(AdvSimd.And(h0, w), AdvSimd.And(h1, w))
            let s1 = AdvSimd.Arm64.AddPairwise(AdvSimd.And(h2, w), AdvSimd.And(h3, w))
            let s2 = AdvSimd.Arm64.AddPairwise(s0, s1)
            let s3 = AdvSimd.Arm64.AddPairwise(s2, s2)
            Vector128.ToScalar(Vector128.AsUInt64 s3)
        else
            uint64 (Vector128.ExtractMostSignificantBits h0)
            ||| (uint64 (Vector128.ExtractMostSignificantBits h1) <<< 16)
            ||| (uint64 (Vector128.ExtractMostSignificantBits h2) <<< 32)
            ||| (uint64 (Vector128.ExtractMostSignificantBits h3) <<< 48)

    /// 벡터에 0 이 아닌 바이트가 하나라도 있는지. ARM 은 umaxp 한 번, x86 은 ptest 입니다.
    let inline private any (v: Vector128<byte>) =
        if AdvSimd.Arm64.IsSupported then
            Vector128.ToScalar(Vector128.AsUInt64(AdvSimd.Arm64.MaxPairwise(Vector128.AsUInt32 v, Vector128.AsUInt32 v))) <> 0UL
        else
            v <> Vector128<byte>.Zero

    // ---- 분류 ----------------------------------------------------------------

    let inline private wsVec (v: Vector128<byte>) =
        Vector128.BitwiseOr(
            Vector128.BitwiseOr(Vector128.Equals(v, Vector128.Create 32uy), Vector128.Equals(v, Vector128.Create 44uy)),
            Vector128.BitwiseOr(
                Vector128.Equals(v, Vector128.Create 10uy),
                Vector128.BitwiseOr(Vector128.Equals(v, Vector128.Create 13uy), Vector128.Equals(v, Vector128.Create 9uy))
            )
        )

    // (c | 0x20) - 'a' < 26 은 대소문자 알파벳을 한 번의 부호 없는 비교로 가립니다.
    let inline private nameVec (v: Vector128<byte>) =
        let alpha =
            Vector128.LessThan(Vector128.Subtract(Vector128.BitwiseOr(v, Vector128.Create 0x20uy), Vector128.Create 97uy), Vector128.Create 26uy)
        let digit = Vector128.LessThan(Vector128.Subtract(v, Vector128.Create 48uy), Vector128.Create 10uy)
        Vector128.BitwiseOr(alpha, Vector128.BitwiseOr(digit, Vector128.Equals(v, Vector128.Create 95uy)))

    let inline private classify32 (v: Vector256<byte>) : struct (uint32 * uint32) =
        let ws =
            Vector256.BitwiseOr(
                Vector256.BitwiseOr(Vector256.Equals(v, Vector256.Create 32uy), Vector256.Equals(v, Vector256.Create 44uy)),
                Vector256.BitwiseOr(
                    Vector256.Equals(v, Vector256.Create 10uy),
                    Vector256.BitwiseOr(Vector256.Equals(v, Vector256.Create 13uy), Vector256.Equals(v, Vector256.Create 9uy))
                )
            )
        let alpha =
            Vector256.LessThan(Vector256.Subtract(Vector256.BitwiseOr(v, Vector256.Create 0x20uy), Vector256.Create 97uy), Vector256.Create 26uy)
        let digit = Vector256.LessThan(Vector256.Subtract(v, Vector256.Create 48uy), Vector256.Create 10uy)
        let name = Vector256.BitwiseOr(alpha, Vector256.BitwiseOr(digit, Vector256.Equals(v, Vector256.Create 95uy)))
        struct (Vector256.ExtractMostSignificantBits ws, Vector256.ExtractMostSignificantBits name)

    /// p[b..b+64) 의 (공백 마스크, 이름 문자 마스크). 비트 i 가 바이트 b+i 입니다.
    let private classify64 (p: nativeptr<byte>) (b: int) : struct (uint64 * uint64) =
        if Vector256.IsHardwareAccelerated then
            let struct (w0, n0) = classify32 (Vector256.Load(NativePtr.add p b))
            let struct (w1, n1) = classify32 (Vector256.Load(NativePtr.add p (b + 32)))
            struct (uint64 w0 ||| (uint64 w1 <<< 32), uint64 n0 ||| (uint64 n1 <<< 32))
        else
            let v0 = Vector128.Load(NativePtr.add p b)
            let v1 = Vector128.Load(NativePtr.add p (b + 16))
            let v2 = Vector128.Load(NativePtr.add p (b + 32))
            let v3 = Vector128.Load(NativePtr.add p (b + 48))
            struct (mask64 (wsVec v0) (wsVec v1) (wsVec v2) (wsVec v3), mask64 (nameVec v0) (nameVec v1) (nameVec v2) (nameVec v3))

    // ---- 특수 문자 찾기 -------------------------------------------------------
    // 모두 [pos, len) 에서 처음 나오는 위치를, 없으면 len 을 돌려줍니다.
    // 한 번에 64바이트를 읽어 네 비교 결과를 OR 하고, 맞는 게 있을 때만 마스크를 만듭니다.
    // 벡터는 len 을 넘어 읽을 수 있지만 그 자리는 공백 패딩이라 맞을 일이 없습니다.

    let inline private find2 (p: nativeptr<byte>) (pos: int) (len: int) (a: byte) (b: byte) =
        let va = Vector128.Create a
        let vb = Vector128.Create b
        let mutable i = pos
        let mutable res = -1
        while res < 0 && i < len do
            let v0 = Vector128.Load(NativePtr.add p i)
            let v1 = Vector128.Load(NativePtr.add p (i + 16))
            let v2 = Vector128.Load(NativePtr.add p (i + 32))
            let v3 = Vector128.Load(NativePtr.add p (i + 48))
            let h0 = Vector128.BitwiseOr(Vector128.Equals(v0, va), Vector128.Equals(v0, vb))
            let h1 = Vector128.BitwiseOr(Vector128.Equals(v1, va), Vector128.Equals(v1, vb))
            let h2 = Vector128.BitwiseOr(Vector128.Equals(v2, va), Vector128.Equals(v2, vb))
            let h3 = Vector128.BitwiseOr(Vector128.Equals(v3, va), Vector128.Equals(v3, vb))
            if any (Vector128.BitwiseOr(Vector128.BitwiseOr(h0, h1), Vector128.BitwiseOr(h2, h3))) then
                res <- i + BitOperations.TrailingZeroCount(mask64 h0 h1 h2 h3)
            else
                i <- i + 64
        if res < 0 || res > len then len else res

    let inline private find4 (p: nativeptr<byte>) (pos: int) (len: int) (a: byte) (b: byte) (c: byte) (d: byte) =
        let va = Vector128.Create a
        let vb = Vector128.Create b
        let vc = Vector128.Create c
        let vd = Vector128.Create d
        let inline hit (v: Vector128<byte>) =
            Vector128.BitwiseOr(
                Vector128.BitwiseOr(Vector128.Equals(v, va), Vector128.Equals(v, vb)),
                Vector128.BitwiseOr(Vector128.Equals(v, vc), Vector128.Equals(v, vd))
            )
        let mutable i = pos
        let mutable res = -1
        while res < 0 && i < len do
            let h0 = hit (Vector128.Load(NativePtr.add p i))
            let h1 = hit (Vector128.Load(NativePtr.add p (i + 16)))
            let h2 = hit (Vector128.Load(NativePtr.add p (i + 32)))
            let h3 = hit (Vector128.Load(NativePtr.add p (i + 48)))
            if any (Vector128.BitwiseOr(Vector128.BitwiseOr(h0, h1), Vector128.BitwiseOr(h2, h3))) then
                res <- i + BitOperations.TrailingZeroCount(mask64 h0 h1 h2 h3)
            else
                i <- i + 64
        if res < 0 || res > len then len else res

    let private findLineEndSimd (p: nativeptr<byte>) (pos: int) (len: int) = find2 p pos len 10uy 13uy

    let private findLineEndScalar (p: nativeptr<byte>) (pos: int) (len: int) =
        let mutable i = pos
        while i < len && at p i <> 10uy && at p i <> 13uy do
            i <- i + 1
        i

    /// 일반 문자열에서 멈출 곳: '"', '\\', '\n', '\r'
    let private findStringSpecialSimd (p: nativeptr<byte>) (pos: int) (len: int) = find4 p pos len 34uy 92uy 10uy 13uy

    let private findStringSpecialScalar (p: nativeptr<byte>) (pos: int) (len: int) =
        let mutable i = pos
        let mutable c = 0uy
        while i < len && (c <- at p i; c <> 34uy && c <> 92uy && c <> 10uy && c <> 13uy) do
            i <- i + 1
        i

    /// 블록 문자열에서 멈출 곳: '"', '\\'
    let private findBlockSpecialSimd (p: nativeptr<byte>) (pos: int) (len: int) = find2 p pos len 34uy 92uy

    let private findBlockSpecialScalar (p: nativeptr<byte>) (pos: int) (len: int) =
        let mutable i = pos
        while i < len && at p i <> 34uy && at p i <> 92uy do
            i <- i + 1
        i

    // ---- 토큰 하나 ------------------------------------------------------------

    let private checkLength (src: Source) (start: int) (len: int) =
        if len > Token.MaxLength then raise (src.Error("Token is longer than 16 MiB", start))

    /// pos 의 '"' 에서 시작하는 일반 문자열의 끝(닫는 '"' 다음) 위치.
    let private scanString (src: Source) (p: nativeptr<byte>) (len: int) (pos: int) (simd: bool) =
        let mutable i = pos + 1
        let mutable fin = -1
        while fin < 0 do
            let j = if simd then findStringSpecialSimd p i len else findStringSpecialScalar p i len
            if j >= len then raise (src.Error("Unterminated string", pos))
            let c = at p j
            if c = 34uy then fin <- j + 1
            elif c = 92uy then i <- j + 2
            else raise (src.Error("Unterminated string", pos))
        fin

    /// pos 의 '"""' 에서 시작하는 블록 문자열의 끝 위치.
    let private scanBlockString (src: Source) (p: nativeptr<byte>) (len: int) (pos: int) (simd: bool) =
        let mutable i = pos + 3
        let mutable fin = -1
        while fin < 0 do
            let j = if simd then findBlockSpecialSimd p i len else findBlockSpecialScalar p i len
            if j >= len then raise (src.Error("Unterminated block string", pos))
            if at p j = 92uy then
                i <- if at p (j + 1) = 34uy && at p (j + 2) = 34uy && at p (j + 3) = 34uy then j + 4 else j + 1
            elif at p (j + 1) = 34uy && at p (j + 2) = 34uy then
                fin <- j + 3
            else
                i <- j + 1
        if fin > len then raise (src.Error("Unterminated block string", pos))
        fin

    let private lexString (src: Source) (p: nativeptr<byte>) (len: int) (pos: int) (simd: bool) (tokens: TokenBuffer) =
        let fin = scanString src p len pos simd
        checkLength src pos (fin - pos)
        tokens.Add(Token.pack TokenKind.String pos (fin - pos))
        fin

    let private lexBlockString (src: Source) (p: nativeptr<byte>) (len: int) (pos: int) (simd: bool) (tokens: TokenBuffer) =
        let fin = scanBlockString src p len pos simd
        checkLength src pos (fin - pos)
        tokens.Add(Token.pack TokenKind.BlockString pos (fin - pos))
        fin

    /// openPos 의 '{' 와 짝 맞는 '}' 다음 위치를 돌려줍니다. 토큰을 만들지 않고 `{` `}` `"` `#` 만
    /// 64바이트씩 벡터로 찾아 깊이·문자열·주석만 따라갑니다.
    let private skipBody (src: Source) (p: nativeptr<byte>) (len: int) (openPos: int) =
        let mutable depth = 1
        let mutable i = openPos + 1
        while depth > 0 do
            let j = find4 p i len 123uy 125uy 34uy 35uy
            if j >= len then raise (src.Error("Unterminated definition body", openPos))
            let c = at p j
            if c = 123uy then
                depth <- depth + 1
                i <- j + 1
            elif c = 125uy then
                depth <- depth - 1
                i <- j + 1
            elif c = 35uy then
                i <- findLineEndSimd p (j + 1) len
            elif at p (j + 1) = 34uy && at p (j + 2) = 34uy then
                i <- scanBlockString src p len j true
            else
                i <- scanString src p len j true
        i

    let private lexNumber (src: Source) (p: nativeptr<byte>) (pos: int) (tokens: TokenBuffer) =
        let mutable i = pos
        if at p i = 45uy then i <- i + 1
        if at p i = 48uy then
            i <- i + 1
            if isDigit (at p i) then raise (src.Error("Invalid number, unexpected digit after 0", i))
        elif isDigit (at p i) then
            while isDigit (at p i) do
                i <- i + 1
        else
            raise (src.Error("Invalid number, expected digit", i))
        let mutable isFloat = false
        if at p i = 46uy then
            isFloat <- true
            i <- i + 1
            if not (isDigit (at p i)) then raise (src.Error("Invalid number, expected digit after '.'", i))
            while isDigit (at p i) do
                i <- i + 1
        if at p i = 101uy || at p i = 69uy then
            isFloat <- true
            i <- i + 1
            if at p i = 43uy || at p i = 45uy then i <- i + 1
            if not (isDigit (at p i)) then raise (src.Error("Invalid number, expected digit in exponent", i))
            while isDigit (at p i) do
                i <- i + 1
        if isNameStart (at p i) || at p i = 46uy then
            raise (src.Error("Invalid number, unexpected character after number", i))
        tokens.Add(Token.pack (if isFloat then TokenKind.Float else TokenKind.Int) pos (i - pos))
        i

    let private describeByte (c: byte) =
        if c >= 32uy && c < 127uy then $"Unexpected character '{(char c)}'"
        else "Unexpected character 0x" + c.ToString("X2")

    /// 이름·공백이 아닌 토큰 하나를 읽거나 주석을 건너뛰고, 다음 위치를 돌려줍니다.
    let private lexOther (src: Source) (p: nativeptr<byte>) (len: int) (pos: int) (simd: bool) (tokens: TokenBuffer) : int =
        let c = at p pos
        if c = 35uy then
            if simd then findLineEndSimd p (pos + 1) len else findLineEndScalar p (pos + 1) len
        elif c = 34uy then
            if at p (pos + 1) = 34uy && at p (pos + 2) = 34uy then lexBlockString src p len pos simd tokens
            else lexString src p len pos simd tokens
        elif c = 45uy || isDigit c then
            lexNumber src p pos tokens
        elif c = 46uy then
            if at p (pos + 1) = 46uy && at p (pos + 2) = 46uy then
                tokens.Add(Token.pack TokenKind.Spread pos 3)
                pos + 3
            else
                raise (src.Error("Unexpected '.', did you mean '...'?", pos))
        else
            let k = punct[int c]
            if k = TokenKind.Eof then raise (src.Error(describeByte c, pos))
            tokens.Add(Token.pack k pos 1)
            pos + 1

    let private bomLength (buf: byte[]) (len: int) =
        if len >= 3 && buf[0] = 0xEFuy && buf[1] = 0xBBuy && buf[2] = 0xBFuy then 3 else 0

    // ---- 전체 -----------------------------------------------------------------

    /// 바이트 단위 레퍼런스 렉서입니다.
    /// [start, stop) 만 렉싱합니다. stop 을 넘는 토큰(끝나지 않은 문자열 등)은 오류입니다.
    /// stop 은 입력 끝이거나 줄 시작이어야 합니다(이름·숫자가 stop 을 넘지 않도록).
    let tokenizeScalarRange (src: Source) (start: int) (stop: int) : TokenBuffer =
        let buf = src.Bytes
        let len = stop
        let tokens = new TokenBuffer((stop - start) / 6 + 64)
        use p = fixed buf
        let mutable pos = if start = 0 then bomLength buf len else start
        while pos < len do
            let c = at p pos
            if isWs c then
                pos <- pos + 1
            elif isNameStart c then
                let start = pos
                pos <- pos + 1
                while isNameChar (at p pos) do
                    pos <- pos + 1
                tokens.Add(Token.pack TokenKind.Name start (pos - start))
            else
                let k = punct[int c]
                if k <> TokenKind.Eof then
                    tokens.Add(Token.pack k pos 1)
                    pos <- pos + 1
                else
                    pos <- lexOther src p len pos false tokens
        tokens.Add(Token.pack TokenKind.Eof len 0)
        tokens

    /// 64바이트 블록 비트마스크로 공백과 이름을 건너뛰는 SIMD 렉서입니다.
    /// tokenizeScalarRange 와 같은 계약의 SIMD 판입니다. 블록은 64바이트 정렬이라 start 앞 바이트를
    /// 읽을 수 있지만 마스크는 pos 부터만 봅니다.
    let tokenizeSimdRange (src: Source) (start: int) (stop: int) : TokenBuffer =
        let buf = src.Bytes
        let len = stop
        let tokens = new TokenBuffer((stop - start) / 6 + 64)
        use p = fixed buf
        let mutable pos = if start = 0 then bomLength buf len else start
        let mutable blockStart = -1
        let mutable ws = 0UL
        let mutable nm = 0UL
        while pos < len do
            let b = pos &&& ~~~63
            if b <> blockStart then
                let struct (w, n) = classify64 p b
                ws <- w
                nm <- n
                blockStart <- b
            let nonWs = (~~~ws) >>> (pos - b)
            if nonWs = 0UL then
                pos <- b + 64
            else
                pos <- pos + BitOperations.TrailingZeroCount nonWs
                if pos < len then
                    let off = pos - b
                    if ((nm >>> off) &&& 1UL) <> 0UL && not (isDigit (at p pos)) then
                        let start = pos
                        let rest = (~~~nm) >>> off
                        if rest <> 0UL then
                            pos <- pos + BitOperations.TrailingZeroCount rest
                        else
                            // 이름이 다음 블록으로 넘어갑니다. 패딩은 공백이라 len 안에서 반드시 끝납니다.
                            let mutable nb = b + 64
                            let mutable fin = -1
                            while fin < 0 do
                                let struct (w, n) = classify64 p nb
                                ws <- w
                                nm <- n
                                blockStart <- nb
                                if n <> System.UInt64.MaxValue then
                                    fin <- nb + BitOperations.TrailingZeroCount(~~~n)
                                else
                                    nb <- nb + 64
                            pos <- fin
                        tokens.Add(Token.pack TokenKind.Name start (pos - start))
                    else
                        // 한 글자 구두점은 함수 호출 없이 표 조회로 바로 처리합니다(가장 흔한 경우).
                        let k = punct[int (at p pos)]
                        if k <> TokenKind.Eof then
                            tokens.Add(Token.pack k pos 1)
                            pos <- pos + 1
                        else
                            pos <- lexOther src p len pos true tokens
        tokens.Add(Token.pack TokenKind.Eof len 0)
        tokens

    /// 머리 모드: 정의의 머리(설명·키워드·이름·implements·디렉티브·변수)만 토큰으로 만들고, 괄호 밖
    /// 맨 바깥 `{ … }` 본문은 skipBody 로 건너뛰어 Body 토큰 하나로 둡니다. 증분 diff 가 정의 경계와
    /// 키만 싸게 얻을 때 씁니다. 본문 안 문법은 검사하지 않습니다(끝나지 않은 문자열·본문은 오류).
    let tokenizeHeadersRange (src: Source) (start: int) (stop: int) : TokenBuffer =
        let buf = src.Bytes
        let len = stop
        let tokens = new TokenBuffer(1024)
        use p = fixed buf
        let mutable pos = if start = 0 then bomLength buf len else start
        let mutable depth = 0 // ( 와 [ 깊이. 그 안의 `{` 는 값(객체)이라 본문이 아닙니다.
        while pos < len do
            let c = at p pos
            if isWs c then
                pos <- pos + 1
            elif isNameStart c then
                let s = pos
                pos <- pos + 1
                while isNameChar (at p pos) do
                    pos <- pos + 1
                tokens.Add(Token.pack TokenKind.Name s (pos - s))
            elif c = 123uy && depth = 0 then
                let e = skipBody src p len pos
                checkLength src pos (e - pos)
                tokens.Add(Token.pack TokenKind.Body pos (e - pos))
                pos <- e
            else
                if c = 40uy || c = 91uy then depth <- depth + 1
                elif (c = 41uy || c = 93uy) && depth > 0 then depth <- depth - 1
                pos <- lexOther src p len pos true tokens
        tokens.Add(Token.pack TokenKind.Eof len 0)
        tokens

    let IsSimdAccelerated = Vector128.IsHardwareAccelerated

    let tokenizeScalar (src: Source) = tokenizeScalarRange src 0 src.Length
    let tokenizeSimd (src: Source) = tokenizeSimdRange src 0 src.Length

    let tokenizeRange (src: Source) (start: int) (stop: int) : TokenBuffer =
        if IsSimdAccelerated then tokenizeSimdRange src start stop else tokenizeScalarRange src start stop

    let tokenize (src: Source) : TokenBuffer =
        if IsSimdAccelerated then tokenizeSimd src else tokenizeScalar src
