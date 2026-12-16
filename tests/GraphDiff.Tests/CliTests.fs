module GraphDiff.Tests.CliTests

open System
open System.IO
open Xunit

let private run (files: (string * string) list) (args: string list) =
    let dir = Directory.CreateTempSubdirectory "graphdiff-cli-"
    try
        for name, text in files do
            File.WriteAllText(Path.Combine(dir.FullName, name), text)
        let resolve (a: string) =
            if files |> List.exists (fun (n, _) -> n = a) then Path.Combine(dir.FullName, a) else a
        let stdout = Console.Out
        let stderr = Console.Error
        use out = new StringWriter()
        use err = new StringWriter()
        Console.SetOut out
        Console.SetError err
        try
            let code = GraphDiff.Cli.Program.main (args |> List.map resolve |> Array.ofList)
            code, out.ToString(), err.ToString()
        finally
            Console.SetOut stdout
            Console.SetError stderr
    finally
        dir.Delete true

let private schemas oldText newText = [ "old.graphql", oldText; "new.graphql", newText ]

[<Fact>]
let ``breaking change exits 1`` () =
    let code, out, _ = run (schemas "type Q { a: Int }" "type Q { b: Int }") [ "schema"; "old.graphql"; "new.graphql"; "--no-color" ]
    Assert.Equal(1, code)
    Assert.Contains("Field 'Q.a' was removed", out)
    Assert.Contains("1 breaking, 0 dangerous, 1 safe", out)

[<Fact>]
let ``no changes exits 0`` () =
    let code, out, _ = run (schemas "type Q { a: Int }" "type Q { a: Int }") [ "schema"; "old.graphql"; "new.graphql" ]
    Assert.Equal(0, code)
    Assert.Contains("No changes.", out)

[<Theory>]
[<InlineData("never", 0)>]
[<InlineData("breaking", 0)>]
[<InlineData("dangerous", 1)>]
[<InlineData("safe", 1)>]
let ``fail-on threshold`` (level: string, expected: int) =
    // 변경은 dangerous(enum 값 추가) 하나뿐입니다.
    let code, _, _ =
        run (schemas "enum E { A }" "enum E { A B }") [ "schema"; "old.graphql"; "new.graphql"; "--fail-on"; level ]
    Assert.Equal(expected, code)

[<Fact>]
let ``markdown output`` () =
    let code, out, _ = run (schemas "enum E { A }" "enum E { A B }") [ "schema"; "old.graphql"; "new.graphql"; "-f"; "markdown" ]
    Assert.Equal(0, code)
    Assert.Contains("| ⚠ | `E.B` |", out)

[<Fact>]
let ``json output`` () =
    let code, out, _ = run (schemas "type Q { a: Int }" "type Q { a: Int! }") [ "schema"; "old.graphql"; "new.graphql"; "-f"; "json" ]
    Assert.Equal(0, code)
    use doc = System.Text.Json.JsonDocument.Parse out
    let root = doc.RootElement
    Assert.Equal(1, root.GetProperty("summary").GetProperty("safe").GetInt32())
    let c = root.GetProperty("changes")[0]
    Assert.Equal("FieldTypeChanged", c.GetProperty("kind").GetString())
    Assert.Equal("Field 'Q.a' changed type from 'Int' to 'Int!'", c.GetProperty("message").GetString())

[<Fact>]
let ``query diff`` () =
    let code, out, _ =
        run [ "a.graphql", "query Q { a b }"; "b.graphql", "query Q { a }" ] [ "query"; "a.graphql"; "b.graphql"; "--no-color" ]
    Assert.Equal(1, code)
    Assert.Contains("Removed field 'b'", out)

[<Fact>]
let ``syntax error exits 2 with position`` () =
    let code, _, err = run (schemas "type Q { a: Int }" "type Q {\n  a Int\n}") [ "schema"; "old.graphql"; "new.graphql" ]
    Assert.Equal(2, code)
    Assert.Contains(":2:5: Expected ':'", err)

[<Theory>]
[<InlineData("schema old.graphql")>]
[<InlineData("schema old.graphql new.graphql --format xml")>]
[<InlineData("schema old.graphql new.graphql --bogus")>]
[<InlineData("frobnicate")>]
[<InlineData("schema - -")>]
let ``usage errors exit 2`` (args: string) =
    let code, _, err = run (schemas "scalar A" "scalar A") (List.ofArray (args.Split ' '))
    Assert.Equal(2, code)
    Assert.Contains("graphdiff:", err)

[<Fact>]
let ``missing file exits 2`` () =
    let code, _, _ = run [] [ "schema"; "/nonexistent/a.graphql"; "/nonexistent/b.graphql" ]
    Assert.Equal(2, code)

[<Fact>]
let ``strict mode reports errors inside identical definitions`` () =
    // 두 문서에 똑같이 든 정의 본문 안의 오류(필드 타입 빠짐)는 기본 모드에서는 건너뛰고, --strict 는 알립니다.
    let broken = "type A { a }\ntype B { b: Int }"
    let fixedB = "type A { a }\ntype B { b: String }"
    let code, out, _ = run (schemas broken fixedB) [ "schema"; "old.graphql"; "new.graphql"; "--no-color" ]
    Assert.Equal(1, code)
    Assert.Contains("Field 'B.b' changed type", out)
    let code, _, err = run (schemas broken fixedB) [ "schema"; "old.graphql"; "new.graphql"; "--strict" ]
    Assert.Equal(2, code)
    Assert.Contains("Expected ':'", err)
