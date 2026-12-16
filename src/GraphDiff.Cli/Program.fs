module GraphDiff.Cli.Program

open System
open System.Diagnostics
open System.IO
open GraphDiff
open GraphDiff.Core
open GraphDiff.Cli.Output

let usage =
    """graphdiff — SIMD GraphQL SDL / query diff

Usage:
  graphdiff schema <old> <new> [options]   Compare two SDL schemas
  graphdiff query  <old> <new> [options]   Compare two executable documents
  graphdiff stats  <file> [--iterations N] [--query]
                                           Measure lex / parse throughput
  graphdiff --version

<old> / <new> are file paths, or '-' for stdin (only one side).

Options:
  -f, --format text|json|markdown   Output format (default: text)
      --fail-on breaking|dangerous|safe|never
                                    Exit 1 when a change at or above this level exists
                                    (default: breaking)
      --no-color                    Disable ANSI colors (also NO_COLOR)
      --strict                      Fully parse both documents and report every syntax
                                    error (the default skips bodies of definitions that
                                    are byte-identical in both documents)

Exit codes: 0 ok, 1 failing changes found, 2 usage or parse error."""

type Options =
    { Format: Format
      FailOn: Severity option
      Color: bool
      Iterations: int
      Query: bool
      Strict: bool
      Positional: string list }

let parseOptions (args: string list) =
    let rec go (o: Options) args =
        match args with
        | [] -> Ok { o with Positional = List.rev o.Positional }
        | ("-f" | "--format") :: v :: rest ->
            match v with
            | "text" -> go { o with Format = Text } rest
            | "json" -> go { o with Format = Json } rest
            | "markdown" | "md" -> go { o with Format = Markdown } rest
            | _ -> Error($"unknown format '{v}'")
        | "--fail-on" :: v :: rest ->
            match v with
            | "breaking" -> go { o with FailOn = Some Severity.Breaking } rest
            | "dangerous" -> go { o with FailOn = Some Severity.Dangerous } rest
            | "safe" | "any" -> go { o with FailOn = Some Severity.Safe } rest
            | "never" | "none" -> go { o with FailOn = None } rest
            | _ -> Error($"unknown --fail-on level '{v}'")
        | "--no-color" :: rest -> go { o with Color = false } rest
        | "--query" :: rest -> go { o with Query = true } rest
        | "--strict" :: rest -> go { o with Strict = true } rest
        | ("-n" | "--iterations") :: v :: rest ->
            match Int32.TryParse v with
            | true, n when n > 0 -> go { o with Iterations = n } rest
            | _ -> Error($"invalid iteration count '{v}'")
        | x :: _ when x.StartsWith "--" -> Error($"unknown option '{x}'")
        | x :: rest -> go { o with Positional = x :: o.Positional } rest
    go
        { Format = Text
          FailOn = Some Severity.Breaking
          Color = not Console.IsOutputRedirected && isNull (Environment.GetEnvironmentVariable "NO_COLOR")
          Iterations = 20
          Query = false
          Strict = false
          Positional = [] }
        args

let load (path: string) =
    if path = "-" then Source.OfStream(Console.OpenStandardInput(), "<stdin>") else Source.OfFile path

let runDiff (isQuery: bool) (o: Options) =
    match o.Positional with
    | [ a; b ] when a = "-" && b = "-" -> Error "only one side can be read from stdin"
    | [ a; b ] ->
        let result =
            match isQuery, o.Strict with
            | true, false -> GraphQLDiff.DiffQueries(load a, load b)
            | true, true -> GraphQLDiff.DiffQueriesStrict(load a, load b)
            | false, false -> GraphQLDiff.DiffSchemas(load a, load b)
            | false, true -> GraphQLDiff.DiffSchemasStrict(load a, load b)
        match o.Format with
        | Json ->
            use ms = new MemoryStream()
            writeJson ms result
            Console.Out.Write(Text.Encoding.UTF8.GetString(ms.GetBuffer(), 0, int ms.Length))
        | Text -> writeText Console.Out o.Color result
        | Markdown -> writeMarkdown Console.Out result
        let failed =
            match o.FailOn, result.MaxSeverity with
            | Some level, sev when sev.HasValue -> sev.Value >= level
            | _ -> false
        Ok(if failed then 1 else 0)
    | _ -> Error "expected two inputs: <old> <new>"

let runStats (o: Options) =
    match o.Positional with
    | [ path ] ->
        let src = load path
        let mb = float src.Length / 1024.0 / 1024.0
        let measure (name: string) (f: unit -> int) =
            f () |> ignore // JIT 데우기
            let sw = Stopwatch.StartNew()
            let mutable last = 0
            for _ in 1 .. o.Iterations do
                last <- f ()
            sw.Stop()
            let per = sw.Elapsed.TotalMilliseconds / float o.Iterations
            let rate = mb / (per / 1000.0)
            Console.WriteLine($"  {name,-14} {per,9:F3} ms  {rate,8:F1} MiB/s  ({last})")
        let simd = if Lexer.IsSimdAccelerated then "on" else "off"
        Console.WriteLine($"{src.Name}: {mb:F2} MiB, SIMD {simd}, {o.Iterations} iterations")
        measure "lex (scalar)" (fun () -> (Lexer.tokenizeScalar src).Count)
        measure "lex (simd)" (fun () -> (Lexer.tokenizeSimd src).Count)
        if o.Query then
            measure "parse query" (fun () -> (QueryParser.parse (Interner()) src).Selections.Length)
        else
            measure "parse schema" (fun () -> (SchemaParser.parse (Interner()) src).Members.Length)
            measure "diff (self)" (fun () ->
                let it = Interner()
                let a = SchemaParser.parse it src
                let b = SchemaParser.parse it src
                (SchemaDiff.diff a b).Changes.Length)
        Ok 0
    | _ -> Error "expected one input file"

[<EntryPoint>]
let main argv =
    let args = List.ofArray argv
    let fail (msg: string) =
        Console.Error.WriteLine("graphdiff: " + msg)
        Console.Error.WriteLine "Run 'graphdiff --help' for usage."
        2
    try
        match args with
        | []
        | [ "-h" ]
        | [ "--help" ]
        | [ "help" ] ->
            Console.WriteLine usage
            0
        | [ "--version" ] ->
            let version = typeof<GraphQLDiff>.Assembly.GetName().Version.ToString(3)
            let simd = if Lexer.IsSimdAccelerated then "on" else "off"
            Console.WriteLine($"graphdiff {version} (SIMD {simd})")
            0
        | cmd :: rest ->
            match parseOptions rest with
            | Error e -> fail e
            | Ok o ->
                let r =
                    match cmd with
                    | "schema" -> runDiff false o
                    | "query" -> runDiff true o
                    | "stats" -> runStats o
                    | _ -> Error($"unknown command '{cmd}'")
                match r with
                | Ok code -> code
                | Error e -> fail e
    with
    | :? GraphQLSyntaxException as e ->
        Console.Error.WriteLine e.Message
        2
    | :? IOException
    | :? UnauthorizedAccessException as e ->
        Console.Error.WriteLine("graphdiff: " + e.Message)
        2
