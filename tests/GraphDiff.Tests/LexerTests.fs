module GraphDiff.Tests.LexerTests

open System
open System.Text
open Xunit
open GraphDiff.Core

let kinds (src: Source) (tokens: TokenBuffer) =
    [ for i in 0 .. tokens.Count - 1 -> Token.kind tokens[i], src.Text(Token.start tokens[i], Token.length tokens[i]) ]

let lex (text: string) =
    let src = Source.OfString text
    kinds src (Lexer.tokenizeSimd src)

/// SIMD 와 스칼라가 같은 토큰(또는 같은 위치의 같은 오류)을 내는지 봅니다.
let assertSame (text: string) =
    let src = Source.OfString text
    let run f =
        try
            Ok((f src: TokenBuffer).ToArray())
        with :? GraphQLSyntaxException as e ->
            Error(e.Offset, e.Reason)
    let scalar = run Lexer.tokenizeScalar
    let simd = run Lexer.tokenizeSimd
    if scalar <> simd then
        failwithf "SIMD and scalar lexers disagree on %A\nscalar: %A\nsimd:   %A" text scalar simd

[<Fact>]
let ``punctuators and names`` () =
    let toks = lex "query Q($id: ID!) { a: user(id: $id) @include(if: true) { ...F ... on User { x } } }"
    Assert.Equal((TokenKind.Name, "query"), toks[0])
    Assert.Contains((TokenKind.Spread, "..."), toks)
    Assert.Equal((TokenKind.Eof, ""), List.last toks)
    Assert.Equal(38, toks.Length)

[<Fact>]
let ``commas and comments are whitespace`` () =
    let toks = lex "a,b # c d e\n,,,f\r\n# trailing"
    Assert.Equal<(TokenKind * string) list>(
        [ TokenKind.Name, "a"; TokenKind.Name, "b"; TokenKind.Name, "f"; TokenKind.Eof, "" ],
        toks
    )

[<Fact>]
let ``numbers`` () =
    let toks = lex "0 -1 12 1.5 -0.25e10 3E-2 7e+1"
    Assert.Equal<TokenKind list>(
        [ TokenKind.Int; TokenKind.Int; TokenKind.Int; TokenKind.Float; TokenKind.Float; TokenKind.Float; TokenKind.Float; TokenKind.Eof ],
        toks |> List.map fst
    )

[<Theory>]
[<InlineData("01")>]
[<InlineData("1.")>]
[<InlineData("1e")>]
[<InlineData("1a")>]
[<InlineData("1.2.3")>]
[<InlineData(".")>]
[<InlineData("\"abc")>]
[<InlineData("\"a\nb\"")>]
[<InlineData("\"\"\"abc\"\"")>]
[<InlineData("%")>]
let ``invalid input is rejected by both lexers`` (text: string) =
    Assert.Throws<GraphQLSyntaxException>(fun () -> Lexer.tokenizeSimd (Source.OfString text) |> ignore) |> ignore
    Assert.Throws<GraphQLSyntaxException>(fun () -> Lexer.tokenizeScalar (Source.OfString text) |> ignore) |> ignore
    assertSame text

[<Fact>]
let ``strings with escapes`` () =
    let toks = lex "\"a\\\"b\\\\\" x"
    Assert.Equal((TokenKind.String, "\"a\\\"b\\\\\""), toks[0])
    Assert.Equal((TokenKind.Name, "x"), toks[1])

[<Fact>]
let ``block strings with escaped triple quotes`` () =
    let toks = lex "\"\"\"a \\\"\"\" \"\" b\"\"\" x"
    Assert.Equal((TokenKind.BlockString, "\"\"\"a \\\"\"\" \"\" b\"\"\""), toks[0])
    Assert.Equal((TokenKind.Name, "x"), toks[1])

[<Fact>]
let ``error position is line and column`` () =
    let e = Assert.Throws<GraphQLSyntaxException>(fun () -> Lexer.tokenizeSimd (Source.OfString "type A {\n  b: %\n}") |> ignore)
    Assert.Equal(2, e.Line)
    Assert.Equal(6, e.Column)

[<Fact>]
let ``byte order mark is skipped`` () =
    let bytes = Array.append [| 0xEFuy; 0xBBuy; 0xBFuy |] (Encoding.UTF8.GetBytes "type")
    let src = Source.OfBytes bytes
    Assert.Equal((TokenKind.Name, "type"), (kinds src (Lexer.tokenizeSimd src))[0])

[<Fact>]
let ``names crossing 64 byte block boundaries`` () =
    for pad in 0..130 do
        for nameLen in [ 1; 2; 63; 64; 65; 127; 128; 129; 200 ] do
            let name = String('n', nameLen)
            assertSame (String(' ', pad) + name + " x")
            assertSame (String(' ', pad) + name)
            assertSame (String(' ', pad) + "\"" + name + "\" " + name)
            assertSame (String(' ', pad) + "# " + name + "\n" + name)

[<Fact>]
let ``utf8 inside strings and comments`` () =
    assertSame "\"한글 문자열 😀\" # 주석 ✓\n이름"
    let toks = lex "\"한글\" a"
    Assert.Equal((TokenKind.String, "\"한글\""), toks[0])
    Assert.Throws<GraphQLSyntaxException>(fun () -> lex "이름" |> ignore) |> ignore

[<Fact>]
let ``simd and scalar agree on random inputs`` () =
    let rng = Random 20261216
    let pieces =
        [| "type"; "Query"; "_a1"; "{"; "}"; "("; ")"; ":"; "!"; "["; "]"; "@"; "$"; "="; "|"; "&"; "..."; " "; "  "
           "\n"; "\r\n"; "\t"; ","; "0"; "-12"; "3.25"; "1e5"; "\"str\""; "\"es\\\"c\""; "\"\"\"blk\n \"\" x\"\"\""
           "# comment\n"; "#"; "\""; "\"\"\""; "\\"; "."; "é"; "x\u0000"; "01"; "1."; "veryLongIdentifierName_0123456789" |]
    for _ in 1..20000 do
        let sb = StringBuilder()
        for _ in 0 .. rng.Next(1, 60) do
            sb.Append(pieces[rng.Next pieces.Length]) |> ignore
        assertSame (sb.ToString())

[<Fact>]
let ``simd and scalar agree on valid random documents`` () =
    let rng = Random 7
    let words = [| "a"; "bb"; "type"; "x123"; "LongName_With_Underscores"; String('z', 70) |]
    for _ in 1..2000 do
        let sb = StringBuilder()
        for _ in 0 .. rng.Next(1, 200) do
            match rng.Next 6 with
            | 0 -> sb.Append(words[rng.Next words.Length]) |> ignore
            | 1 -> sb.Append(String(' ', rng.Next 70)) |> ignore
            | 2 -> sb.Append("\"" + String('s', rng.Next 80) + "\"") |> ignore
            | 3 -> sb.Append("# " + String('c', rng.Next 90) + "\n") |> ignore
            | 4 -> sb.Append("{}()[]:!@$=|&,"[rng.Next 14]) |> ignore
            | _ -> sb.Append(" " + string (rng.Next()) + " ") |> ignore
            sb.Append ' ' |> ignore
        let text = sb.ToString()
        assertSame text
        Lexer.tokenizeSimd (Source.OfString text) |> ignore
