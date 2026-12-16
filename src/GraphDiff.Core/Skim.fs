namespace GraphDiff.Core

/// 최상위 정의 하나의 위치와 열쇠입니다.
[<Struct>]
type internal DefSpan =
    { /// 같은 대상을 가리키는 정의끼리 같은 값입니다. 타입(과 그 extend)은 이름 해시의 짝수,
      /// 디렉티브는 홀수, schema 정의는 0 입니다.
      Key: uint64
      /// 타입 종류(TypeKind). 디렉티브·schema 는 255.
      Kind: byte
      IsExtension: bool
      FirstToken: int
      EndToken: int
      ByteStart: int
      ByteEnd: int }

/// 파서와 같은 문법을 따라가되 아무것도 만들지 않고 최상위 정의의 경계만 찾습니다.
///
/// 이름 인터닝·구조체 생성·설명 해시를 하지 않으므로 파싱보다 훨씬 쌉니다. 문법 오류는 파서와 같은
/// 메시지로 냅니다. 증분 diff 는 이 경계로 두 문서에서 바이트가 똑같은 정의를 찾아 파싱을 건너뜁니다.
module internal Skim =
    [<Literal>]
    let SchemaKey = 0UL

    let typeKey (bytes: byte[]) (start: int) (len: int) =
        let h = Interner.Hash64(bytes, start, len) &&& ~~~1UL
        if h = 0UL then 2UL else h

    let directiveKey (bytes: byte[]) (start: int) (len: int) = Interner.Hash64(bytes, start, len) ||| 1UL

    let typeKeyOf (name: string) =
        let b = System.Text.Encoding.UTF8.GetBytes name
        typeKey b 0 b.Length

    let schema (src: Source) (tokens: TokenBuffer) (interner: Interner) : DefSpan[] =
        let c = Cursor(src, tokens, interner)
        let bytes = src.Bytes
        let out = ResizeArray<DefSpan>(tokens.Count / 32 + 8)

        let inputValue () =
            c.SkipDescription()
            c.SkipName()
            c.Expect TokenKind.Colon
            c.SkipType 0
            if c.Skip TokenKind.Equals then c.SkipValue()
            c.SkipDirectives()

        let argumentsDef () =
            if c.Skip TokenKind.ParenL then
                while c.Kind <> TokenKind.ParenR do
                    if c.Kind = TokenKind.Eof then c.Fail "Unterminated argument list"
                    inputValue ()
                c.Advance()

        let field () =
            c.SkipDescription()
            c.SkipName()
            argumentsDef ()
            c.Expect TokenKind.Colon
            c.SkipType 0
            c.SkipDirectives()

        let enumValue () =
            c.SkipDescription()
            c.SkipName()
            c.SkipDirectives()

        let block (item: unit -> unit) =
            if c.Skip TokenKind.BraceL then
                while c.Kind <> TokenKind.BraceR do
                    if c.Kind = TokenKind.Eof then c.Fail "Unterminated definition body"
                    item ()
                c.Advance()

        let nameKey () =
            let t = c.Token
            c.SkipName()
            typeKey bytes (Token.start t) (Token.length t)

        let isLocation (t: uint64) =
            let mutable found = false
            let mutable id = Kw.LocationBase
            while not found && id < Kw.LocationBase + Kw.LocationCount do
                found <- interner.Matches(id, bytes, Token.start t, Token.length t)
                id <- id + 1
            found

        while c.Kind <> TokenKind.Eof do
            let first = c.Index
            let hasDesc = c.Kind = TokenKind.String || c.Kind = TokenKind.BlockString
            c.SkipDescription()
            if c.Kind <> TokenKind.Name then c.Fail($"Expected definition, found {(c.Describe())}")
            let ext = c.IsKeyword Kw.Extend
            if ext then
                if hasDesc then c.Fail "Extensions cannot have a description"
                c.Advance()
            let mutable key = SchemaKey
            let mutable kind = 255uy
            if c.IsKeyword Kw.Schema then
                c.Advance()
                c.SkipDirectives()
                if c.Kind = TokenKind.BraceL || not ext then
                    c.Expect TokenKind.BraceL
                    while c.Kind <> TokenKind.BraceR do
                        if not (c.IsKeyword Kw.Query || c.IsKeyword Kw.Mutation || c.IsKeyword Kw.Subscription) then
                            c.Fail($"Expected operation type, found {(c.Describe())}")
                        c.Advance()
                        c.Expect TokenKind.Colon
                        c.SkipName()
                    c.Advance()
            elif c.IsKeyword Kw.Scalar then
                c.Advance()
                kind <- byte TypeKind.Scalar
                key <- nameKey ()
                c.SkipDirectives()
            elif c.IsKeyword Kw.Type || c.IsKeyword Kw.Interface then
                kind <- byte (if c.IsKeyword Kw.Type then TypeKind.Object else TypeKind.Interface)
                c.Advance()
                key <- nameKey ()
                if c.IsKeyword Kw.Implements then
                    c.Advance()
                    c.Skip TokenKind.Amp |> ignore
                    c.SkipName()
                    while c.Skip TokenKind.Amp do
                        c.SkipName()
                c.SkipDirectives()
                block field
            elif c.IsKeyword Kw.Union then
                c.Advance()
                kind <- byte TypeKind.Union
                key <- nameKey ()
                c.SkipDirectives()
                if c.Skip TokenKind.Equals then
                    c.Skip TokenKind.Pipe |> ignore
                    c.SkipName()
                    while c.Skip TokenKind.Pipe do
                        c.SkipName()
            elif c.IsKeyword Kw.Enum then
                c.Advance()
                kind <- byte TypeKind.Enum
                key <- nameKey ()
                c.SkipDirectives()
                block enumValue
            elif c.IsKeyword Kw.Input then
                c.Advance()
                kind <- byte TypeKind.InputObject
                key <- nameKey ()
                c.SkipDirectives()
                block inputValue
            elif c.IsKeyword Kw.Directive && not ext then
                c.Advance()
                c.Expect TokenKind.At
                let t = c.Token
                c.SkipName()
                key <- directiveKey bytes (Token.start t) (Token.length t)
                argumentsDef ()
                if c.IsKeyword Kw.Repeatable then c.Advance()
                c.ExpectKeyword Kw.On
                c.Skip TokenKind.Pipe |> ignore
                let mutable more = true
                while more do
                    let loc = c.Token
                    c.SkipName()
                    if not (isLocation loc) then
                        raise (src.Error($"Unknown directive location '{(src.Text(Token.start loc, Token.length loc))}'", Token.start loc))
                    more <- c.Skip TokenKind.Pipe
            elif c.IsKeyword Kw.Query || c.IsKeyword Kw.Mutation || c.IsKeyword Kw.Subscription || c.IsKeyword Kw.Fragment then
                c.Fail "Executable definitions are not allowed in a schema document"
            else
                c.Fail($"Unexpected {(c.Describe())}")
            let lastTok = c.TokenAt(c.Index - 1)
            out.Add
                { Key = key
                  Kind = kind
                  IsExtension = ext
                  FirstToken = first
                  EndToken = c.Index
                  ByteStart = Token.start (c.TokenAt first)
                  ByteEnd = Token.start lastTok + Token.length lastTok }
        out.ToArray()
