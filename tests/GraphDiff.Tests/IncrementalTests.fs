module GraphDiff.Tests.IncrementalTests

open System
open System.IO
open System.Text
open Xunit
open GraphDiff.Core

let private result (r: DiffResult) =
    r.Changes |> Array.map (fun c -> c.Kind, c.Severity, c.Path, c.Message) |> List.ofArray

let private outcome (f: unit -> DiffResult) =
    try
        Ok(result (f ()))
    with :? GraphQLSyntaxException as e ->
        Error e.Message

/// 머리 모드는 두 문서에서 바이트가 같은 정의의 본문을 검사하지 않습니다. 그래서 전체 diff 는 오류인데
/// 머리 모드는 성공하거나 다른 오류를 내는 경우를, 오류가 두 문서 모두에 있을 때(각각 통째로 파싱하면
/// 둘 다 실패)만 허용합니다. 전체 diff 가 성공하면 머리 모드도 같은 결과여야 합니다.
let private headerRelaxation (variant: string) full inc (parse: string -> unit) (oldText: string) (newText: string) =
    let fails (t: string) =
        try
            parse t
            false
        with :? GraphQLSyntaxException ->
            true
    (variant = "default" || variant.StartsWith "headers")
    && (match full, inc with
        // 성공하거나, 건너뛴 본문 대신 다른(바뀐) 정의의 오류를 낸 경우
        | Error _, _ -> fails oldText && fails newText
        | _ -> false)

/// 증분 diff 와 전체 diff 가 같은 변경(또는 같은 오류)을 내는지 봅니다.
let assertSame (oldText: string) (newText: string) =
    let full = outcome (fun () -> SchemaIncremental.diffFull (Source.OfString(oldText, "old")) (Source.OfString(newText, "new")))
    // 기본 설정, 모두 순차, 그리고 아주 작은 조각 + 항상 병렬 + 항상 동시 파싱(remap)으로 강제한 경우.
    // 작은 조각은 경계를 블록 문자열·정의 가운데에 자주 떨어뜨려 추측 실패 → 순차 경로도 함께 검증합니다.
    let variants =
        [ "default", (fun a b -> SchemaIncremental.diff a b)
          "sequential, no align", SchemaIncremental.diffWith Int32.MaxValue Int32.MaxValue Int32.MaxValue false 0.0
          "forced parallel, no align", SchemaIncremental.diffWith 48 0 0 false 0.0
          "align, sequential", SchemaIncremental.diffWith Int32.MaxValue Int32.MaxValue Int32.MaxValue false 1.0
          "align, forced parallel", SchemaIncremental.diffWith 48 0 0 false 1.0
          "align, give up early", SchemaIncremental.diffWith 48 0 0 false 0.0001
          "headers, sequential", SchemaIncremental.diffWith Int32.MaxValue Int32.MaxValue Int32.MaxValue true 0.0
          "headers, forced parallel", SchemaIncremental.diffWith 48 0 0 true 0.0 ]
    for name, f in variants do
        let inc = outcome (fun () -> f (Source.OfString(oldText, "old")) (Source.OfString(newText, "new")))
        if full <> inc && not (headerRelaxation name full inc (fun t -> SchemaParser.parse (Interner()) (Source.OfString t) |> ignore) oldText newText) then
            failwithf "incremental (%s) and full diff disagree\n--- old\n%s\n--- new\n%s\nfull: %A\nincremental: %A" name oldText newText full inc

[<Fact>]
let ``extensions, schema definitions and root types`` () =
    let cases =
        [ "type Query { a: Int }", "type Query { a: Int } extend type Query { b: Int }"
          "type Query { a: Int } extend type Query { b: Int }", "type Query { a: Int } extend type Query { b: String }"
          "type Q { a: Int } type Query { a: Int }", "schema { query: Q } type Q { a: Int } type Query { a: Int }"
          "schema { query: Q } type Q { a: Int }", "schema { query: Q } extend schema { mutation: Q } type Q { a: Int }"
          "type Query { a: Int }", "type Query { a: Int } type Mutation { a: Int }"
          "type Query { a: Int } type Mutation { a: Int }", "type Mutation { a: Int }"
          "directive @a on FIELD type Query { a: Int }", "directive @a on FIELD | QUERY type Query { a: Int }"
          "directive @a on FIELD", "type a { a: Int } directive @a on FIELD"
          "scalar A", "type A { a: Int }"
          "\"d\" type A { a: Int }", "\"\"\"\n  d\n\"\"\"\ntype A { a: Int }"
          "type A { a: Int }", "type A {\n  a: Int\n}"
          "type A { a: Int }", "type A { a: Int } # comment"
          "type A { a: Int } type A { a: Int }", "type A { a: Int } type A { a: Int }"
          "type A { a: Int } extend input A { b: Int }", "type A { a: Int } extend input A { b: Int }"
          "type A { a: Int }", "type A { a Int }"
          "type A { a: Int }", "query { a }"
          "directive @a on NOWHERE", "directive @a on NOWHERE" ]
    for a, b in cases do
        assertSame a b
        assertSame b a

// ---- 무작위 변형 ----

let private baseSchema (rng: Random) =
    let sb = StringBuilder()
    sb.Append("schema { query: Query }\n") |> ignore
    sb.Append("type Query {\n") |> ignore
    for i in 0..9 do
        sb.AppendFormat("  t{0}(id: ID!, first: Int = 10): T{0}\n", i) |> ignore
    sb.Append("}\n") |> ignore
    for i in 0..19 do
        match i % 5 with
        | 0 -> sb.AppendFormat("enum E{0} {{\n  A\n  B\n  C\n}}\n", i) |> ignore
        | 1 -> sb.AppendFormat("input I{0} {{\n  a: Int\n  b: String!\n}}\n", i) |> ignore
        | 2 -> sb.AppendFormat("union U{0} = T{1} | T{2}\n", i, i - 2, i - 1) |> ignore
        | _ ->
            sb.AppendFormat("\"\"\"\nType {0}\n\"\"\"\ntype T{0} implements Node {{\n", i) |> ignore
            for f in 0 .. 2 + rng.Next 4 do
                sb.AppendFormat("  f{0}(x: Int): String\n", f) |> ignore
            sb.Append("  id: ID!\n}\n") |> ignore
    sb.Append("interface Node {\n  id: ID!\n}\n") |> ignore
    sb.Append("directive @tag(name: String) repeatable on FIELD_DEFINITION | OBJECT\n") |> ignore
    sb.Append("scalar Date\n") |> ignore
    sb.ToString()

/// 줄 단위로 문법이 깨지지 않게 바꿉니다.
let private mutate (rng: Random) (text: string) =
    let lines = text.Split('\n') |> ResizeArray
    for _ in 1 .. 1 + rng.Next 4 do
        let i = rng.Next lines.Count
        let line = lines[i]
        match rng.Next 9 with
        | 0 when line.StartsWith "  f" -> lines[i] <- line + "!"
        | 1 when line.StartsWith "  f" -> lines[i] <- line.Replace("(x: Int)", "(x: Int!)")
        | 2 when line.StartsWith "  f" -> lines[i] <- line.Replace("  f", "  g")
        | 3 when line = "  B" -> lines[i] <- "  B @deprecated"
        | 4 when line = "  C" -> lines[i] <- "  D"
        | 5 -> lines.Insert(i, $"extend type T{rng.Next 20} @tag(name: \"x\")")
        | 6 -> lines.Insert(i, $"type Extra{rng.Next 5} {{ a: Int }}")
        | 7 when line.StartsWith "type " || line.StartsWith "enum " -> lines[i] <- "  " + line
        | 8 when line.StartsWith "  t" -> lines[i] <- line.Replace("first: Int = 10", "first: Int = 20")
        | _ -> ()
    String.Join("\n", lines)

[<Fact>]
let ``incremental equals full on random mutations`` () =
    let rng = Random 4242
    for _ in 1..3000 do
        let a = baseSchema (Random(rng.Next()))
        SchemaParser.parse (Interner()) (Source.OfString a) |> ignore
        let b = mutate rng a
        let c = mutate rng b
        assertSame a b
        assertSame b c
        assertSame c a

[<Fact>]
let ``incremental equals full on the GitHub schema`` () =
    let rec findRoot (dir: DirectoryInfo) =
        if isNull dir then null
        elif File.Exists(Path.Combine(dir.FullName, "GraphDiff.slnx")) then dir.FullName
        else findRoot dir.Parent
    let root = findRoot (DirectoryInfo AppContext.BaseDirectory)
    let path = if isNull root then "" else Path.Combine(root, "bench", "data", "github.graphql")
    if File.Exists path then
        let text = File.ReadAllText path
        let rng = Random 1
        let lines = text.Split('\n')
        // 필드 줄 몇 개에 ! 를 붙이거나 이름을 바꿉니다.
        let mutated =
            lines
            |> Array.map (fun l ->
                if l.StartsWith "  " && l.Contains ": " && not (l.Contains "\"") && not (l.Contains "(") && rng.Next 60 = 0 then
                    if rng.Next 2 = 0 then l.TrimEnd('!') + "!" else l.Replace(": ", "Renamed: ")
                else
                    l)
        let b = String.Join("\n", mutated)
        assertSame text b
        assertSame b text
        assertSame text text

// ---- 쿼리 ----

let assertSameQuery (oldText: string) (newText: string) =
    let full = outcome (fun () -> QueryIncremental.diffFull (Source.OfString(oldText, "old")) (Source.OfString(newText, "new")))
    let variants =
        [ "default", (fun a b -> QueryIncremental.diff a b)
          "sequential, no align", QueryIncremental.diffWith Int32.MaxValue Int32.MaxValue Int32.MaxValue false 0.0
          "forced parallel, no align", QueryIncremental.diffWith 48 0 0 false 0.0
          "align, sequential", QueryIncremental.diffWith Int32.MaxValue Int32.MaxValue Int32.MaxValue false 1.0
          "align, forced parallel", QueryIncremental.diffWith 48 0 0 false 1.0
          "align, give up early", QueryIncremental.diffWith 48 0 0 false 0.0001
          "headers, sequential", QueryIncremental.diffWith Int32.MaxValue Int32.MaxValue Int32.MaxValue true 0.0
          "headers, forced parallel", QueryIncremental.diffWith 48 0 0 true 0.0 ]
    for name, f in variants do
        let inc = outcome (fun () -> f (Source.OfString(oldText, "old")) (Source.OfString(newText, "new")))
        if full <> inc && not (headerRelaxation name full inc (fun t -> QueryParser.parse (Interner()) (Source.OfString t) |> ignore) oldText newText) then
            failwithf "incremental query (%s) and full diff disagree\n--- old\n%s\n--- new\n%s\nfull: %A\nincremental: %A" name oldText newText full inc

[<Fact>]
let ``query edge cases`` () =
    let cases =
        [ "{ a }\n{ b }", "{ a }\n{ b c }"
          "{ a }\n{ b }", "{ x }\n{ a }\n{ b }"
          "{ a }\nquery Q { b }", "query Q { b }\n{ a }"
          "query { a }", "mutation { a }"
          "query Q { a }", "mutation Q { a }"
          "query Q { a }\nquery Q { a }", "query Q { a }\nquery Q { a }"
          "fragment F on T { a }\nfragment F on T { a }", "fragment F on T { a }\nfragment F on T { a }"
          "query Q { a }", "query Q { a"
          "query Q { a }", "query Q { }"
          "query Q { a }", "type T { a: Int }"
          "query Q($a: Int) { a(x: $a) }", "query Q($a: Int!) { a(x: $a) }"
          "query F { a }\nfragment F on T { a }", "query F { a }\nfragment F on U { a }"
          "query Q { ...F }\nfragment F on T { a }", "query Q { ...F }\nfragment F on T { a b }"
          "query Q { a }\n\"desc\"", "query Q { a }"
          "query Q { x: a y: b }", "query Q { x: b y: b }"
          "query Q { x: a(n: 1) }", "query Q { x: a(n: 2) }" ]
    for a, b in cases do
        assertSameQuery a b
        assertSameQuery b a

let private baseQueries (rng: Random) =
    let sb = StringBuilder()
    let rec sel (depth: int) (indent: string) =
        sb.Append(indent).Append("id\n") |> ignore
        for k in 0 .. 1 + rng.Next 4 do
            sb.Append(indent) |> ignore
            if rng.Next 4 = 0 then sb.AppendFormat("a{0}: ", k) |> ignore
            sb.AppendFormat("f{0}", k) |> ignore
            if rng.Next 3 = 0 then sb.Append("(first: 10)") |> ignore
            if depth < 3 && rng.Next 3 = 0 then
                sb.Append(" {\n") |> ignore
                sel (depth + 1) (indent + "  ")
                sb.Append(indent).Append("}\n") |> ignore
            else
                sb.Append('\n') |> ignore
        if rng.Next 4 = 0 then sb.Append(indent).Append("...Common\n") |> ignore
    for i in 0 .. 4 + rng.Next 8 do
        if rng.Next 6 = 0 then
            sb.Append("{\n") |> ignore
        else
            sb.AppendFormat("query Op{0}($id: ID!, $n: Int = 10) {{\n", i) |> ignore
        sel 0 "  "
        sb.Append("}\n\n") |> ignore
    // 인자 값의 블록 문자열 안에 맨 앞 칸 `}` 줄을 넣어, 조각 경계 추측이 문자열 안에 떨어지는 경우를 만듭니다.
    sb.Append("fragment Common on Node {\n  id\n  text(format: \"\"\"\n}\n\n\"\"\")\n}\n") |> ignore
    sb.ToString()

let private mutateQueries (rng: Random) (text: string) =
    let lines = text.Split('\n') |> ResizeArray
    for _ in 1 .. 1 + rng.Next 3 do
        let i = rng.Next lines.Count
        let line = lines[i]
        match rng.Next 7 with
        | 0 when (line.Trim().StartsWith "f" || line.Trim().StartsWith "a") && not (line.EndsWith "{") -> lines[i] <- line + "Renamed"
        | 1 when line.Contains "(first: 10)" -> lines[i] <- line.Replace("(first: 10)", "(first: 20)")
        | 2 when line.StartsWith "query Op" -> lines[i] <- line.Replace("$n: Int = 10", "$n: Int!")
        | 3 when line.Trim() = "id" -> lines[i] <- line + "\n" + line.Replace("id", "extra")
        | 4 -> lines.Insert(i, $"query Added{rng.Next 3} {{ x }}")
        | 5 when line.StartsWith "query Op" -> lines[i] <- line.Replace("query", "mutation")
        | 6 when line = "{" -> lines[i] <- "query Named {"
        | 0 when line.Contains ": f" -> lines[i] <- line.Replace(": f", ": g")
        | _ -> ()
    String.Join("\n", lines)

[<Fact>]
let ``incremental query diff equals full on random mutations`` () =
    let rng = Random 777
    for _ in 1..2000 do
        let a = baseQueries (Random(rng.Next()))
        // 생성한 원본이 실제로 파싱되는지(오류 대 오류만 비교하는 일이 없도록) 확인합니다.
        QueryParser.parse (Interner()) (Source.OfString a) |> ignore
        let b = mutateQueries rng a
        let c = mutateQueries rng b
        assertSameQuery a b
        assertSameQuery b c
        assertSameQuery c a

/// 머리 모드는 실패하면 조용히 전체 경로로 넘어가므로, 올바른 입력에서는 실제로 머리 모드가 쓰였는지 봅니다
/// (그렇지 않으면 위 동등성 테스트가 머리 모드를 검증하지 못합니다).
[<Fact>]
let ``header mode is used for valid documents`` () =
    let labels = System.Collections.Concurrent.ConcurrentBag<string>()
    let tracer = Action<string, float>(fun label _ -> labels.Add label)
    Incremental.Trace <- tracer
    try
        let rng = Random 5
        let mutable runs = 0
        for _ in 1..200 do
            let a = baseSchema (Random(rng.Next()))
            try
                SchemaIncremental.diffWith 48 0 0 true 0.0 (Source.OfString a) (Source.OfString(mutate rng a)) |> ignore
            with :? GraphQLSyntaxException ->
                () // 변형이 문법을 깨뜨린 경우
            SchemaIncremental.diffWith Int32.MaxValue Int32.MaxValue Int32.MaxValue true 0.0 (Source.OfString a) (Source.OfString a) |> ignore
            let q = baseQueries (Random(rng.Next()))
            QueryIncremental.diffWith 48 0 0 true 0.0 (Source.OfString q) (Source.OfString q) |> ignore
            runs <- runs + 3
        let used = labels |> Seq.filter (fun l -> l = "prepare old (headers)") |> Seq.length
        // 변형한 쪽은 문법이 깨질 수 있어 전부는 아니지만, 변형하지 않은 두 경우는 반드시 머리 모드여야 합니다.
        Assert.True(used >= 400, $"header mode used {used} of {runs} runs")
    finally
        Incremental.Trace <- null
