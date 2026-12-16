module GraphDiff.Bench.Benchmarks

open System
open System.Text
open BenchmarkDotNet.Attributes
open GraphDiff
open GraphDiff.Core
open HotChocolate.Language

/// 비교 대상들도 가장 빠른 설정으로 맞춥니다. GraphDiff 는 위치·주석을 저장하지 않으므로
/// HotChocolate 는 위치 기록을 끄고 보안 제한(필드 2048개 등)을 풀며,
/// GraphQL-Parser 는 주석·위치를 무시합니다.
let hcOptions =
    HotChocolate.Language.ParserOptions(
        noLocations = true,
        maxAllowedNodes = Int32.MaxValue,
        maxAllowedTokens = Int32.MaxValue,
        maxAllowedFields = Int32.MaxValue
    )

let gqlOptions = GraphQLParser.ParserOptions(Ignore = GraphQLParser.IgnoreOptions.All)

/// 렉서만: 바이트 → 토큰 스트림.
[<MemoryDiagnoser>]
type Lex() =
    let mutable bytes: byte[] = null
    let mutable chars: ReadOnlyMemory<char> = ReadOnlyMemory.Empty
    let mutable src: Source = Unchecked.defaultof<_>

    [<Params("github", "synthetic")>]
    member val Input = "" with get, set

    [<GlobalSetup>]
    member this.Setup() =
        bytes <- Data.load this.Input
        chars <- (Encoding.UTF8.GetString bytes).AsMemory()
        src <- Source.OfBytes bytes

    [<Benchmark(Baseline = true, Description = "GraphDiff SIMD")>]
    member _.GraphDiffSimd() =
        use t = Lexer.tokenizeSimd src
        t.Count

    [<Benchmark(Description = "GraphDiff scalar")>]
    member _.GraphDiffScalar() =
        use t = Lexer.tokenizeScalar src
        t.Count

    [<Benchmark(Description = "HotChocolate Utf8GraphQLReader")>]
    member _.HotChocolate() =
        let mutable reader = Utf8GraphQLReader(ReadOnlySpan<byte>(bytes))
        let mutable n = 0
        while reader.Read() do
            n <- n + 1
        n

    [<Benchmark(Description = "GraphQL-Parser Lexer")>]
    member _.GraphQLParser() =
        let mutable n = 0
        let mutable pos = 0
        let mutable fin = false
        while not fin do
            let t = GraphQLParser.Lexer.Lex(chars, pos)
            if t.Kind = GraphQLParser.TokenKind.EOF then fin <- true
            n <- n + 1
            pos <- t.End
        n

/// 파서: 바이트 → 문서 모델. GraphDiff 는 패딩 버퍼 복사(Source.OfBytes)까지 포함합니다.
[<MemoryDiagnoser>]
type ParseSchema() =
    let mutable bytes: byte[] = null
    let mutable text: string = null

    [<Params("github", "synthetic")>]
    member val Input = "" with get, set

    [<GlobalSetup>]
    member this.Setup() =
        bytes <- Data.load this.Input
        text <- Encoding.UTF8.GetString bytes

    [<Benchmark(Baseline = true, Description = "GraphDiff")>]
    member _.GraphDiff() =
        (SchemaParser.parse (Interner()) (Source.OfBytes bytes)).Members.Length

    [<Benchmark(Description = "HotChocolate Utf8GraphQLParser")>]
    member _.HotChocolate() = (Utf8GraphQLParser.Parse(ReadOnlySpan<byte>(bytes), hcOptions)).Definitions.Count

    [<Benchmark(Description = "GraphQL-Parser")>]
    member _.GraphQLParser() = (GraphQLParser.Parser.Parse(text.AsMemory(), gqlOptions)).Definitions.Count

[<MemoryDiagnoser>]
type ParseQuery() =
    let mutable bytes: byte[] = null
    let mutable text: string = null

    [<GlobalSetup>]
    member _.Setup() =
        bytes <- Data.load "queries"
        text <- Encoding.UTF8.GetString bytes

    [<Benchmark(Baseline = true, Description = "GraphDiff")>]
    member _.GraphDiff() =
        (QueryParser.parse (Interner()) (Source.OfBytes bytes)).Selections.Length

    [<Benchmark(Description = "HotChocolate Utf8GraphQLParser")>]
    member _.HotChocolate() = (Utf8GraphQLParser.Parse(ReadOnlySpan<byte>(bytes), hcOptions)).Definitions.Count

    [<Benchmark(Description = "GraphQL-Parser")>]
    member _.GraphQLParser() = (GraphQLParser.Parser.Parse(text.AsMemory(), gqlOptions)).Definitions.Count

/// diff: 두 문서를 파싱하고 비교하기까지(End-to-end), 그리고 파싱된 문서 비교만(DiffOnly).
[<MemoryDiagnoser>]
type Diff() =
    let mutable oldBytes: byte[] = null
    let mutable newBytes: byte[] = null
    let mutable isQuery = false
    let mutable schemas = Unchecked.defaultof<SchemaDocument * SchemaDocument>
    let mutable docs = Unchecked.defaultof<QueryDocument * QueryDocument>

    [<Params("github", "github-few", "synthetic", "queries", "queries-few")>]
    member val Input = "" with get, set

    [<GlobalSetup>]
    member this.Setup() =
        oldBytes <- Data.load this.Input
        newBytes <- Data.load (this.Input + "-new")
        isQuery <- this.Input.StartsWith "queries"
        let it = Interner()
        if isQuery then
            docs <- QueryParser.parse it (Source.OfBytes oldBytes), QueryParser.parse it (Source.OfBytes newBytes)
        else
            schemas <- SchemaParser.parse it (Source.OfBytes oldBytes), SchemaParser.parse it (Source.OfBytes newBytes)

    [<Benchmark(Description = "End-to-end (incremental)")>]
    member _.EndToEnd() =
        let r =
            if isQuery then GraphQLDiff.DiffQueries(ReadOnlySpan<byte>(oldBytes), ReadOnlySpan<byte>(newBytes))
            else GraphQLDiff.DiffSchemas(ReadOnlySpan<byte>(oldBytes), ReadOnlySpan<byte>(newBytes))
        r.Changes.Length

    [<Benchmark(Description = "End-to-end, full parse (before)")>]
    member _.EndToEndFull() =
        let r =
            if isQuery then QueryIncremental.diffFull (Source.OfBytes oldBytes) (Source.OfBytes newBytes)
            else SchemaIncremental.diffFull (Source.OfBytes oldBytes) (Source.OfBytes newBytes)
        r.Changes.Length

    [<Benchmark(Description = "Diff only (pre-parsed)")>]
    member _.DiffOnly() =
        if isQuery then (QueryDiff.diff (fst docs) (snd docs)).Changes.Length
        else (SchemaDiff.diff (fst schemas) (snd schemas)).Changes.Length
