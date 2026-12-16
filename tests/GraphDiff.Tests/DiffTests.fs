module GraphDiff.Tests.DiffTests

open Xunit
open GraphDiff
open GraphDiff.Core

let changes (result: DiffResult) =
    result.Changes |> Array.map (fun c -> c.Kind, c.Severity, c.Path) |> List.ofArray

let schemaDiff (a: string) (b: string) = changes (GraphQLDiff.DiffSchemas(a, b))
let queryDiff (a: string) (b: string) = changes (GraphQLDiff.DiffQueries(a, b))

let single a b = schemaDiff a b |> List.exactlyOne

[<Fact>]
let ``identical schemas have no changes`` () =
    let s = "type Query { a(x: Int = 1): [String!]! @deprecated } enum E { A B } union U = Query"
    Assert.Empty(schemaDiff s s)

[<Fact>]
let ``formatting, ordering and comments do not matter`` () =
    let a = "type Query { b: Int, a(y: Int, x: Int = 1): String }\nenum E { A B }"
    let b = "# comment\nenum E {\n  A\n  B\n}\ntype Query {\n  a(x: Int = 1 y: Int): String\n  b: Int\n}"
    Assert.Empty(schemaDiff a b)

[<Fact>]
let ``type added and removed`` () =
    Assert.Equal((ChangeKind.TypeAdded, Severity.Safe, "B"), single "type A { a: Int }" "type A { a: Int } type B { b: Int }")
    Assert.Equal((ChangeKind.TypeRemoved, Severity.Breaking, "B"), single "type A { a: Int } type B { b: Int }" "type A { a: Int }")
    Assert.Equal((ChangeKind.TypeKindChanged, Severity.Breaking, "A"), single "type A { a: Int }" "input A { a: Int }")

[<Theory>]
[<InlineData("String", "String!", Severity.Safe)>]
[<InlineData("String!", "String", Severity.Breaking)>]
[<InlineData("[String]", "[String!]!", Severity.Safe)>]
[<InlineData("[String!]", "[String]", Severity.Breaking)>]
[<InlineData("String", "[String]", Severity.Breaking)>]
[<InlineData("String", "Int", Severity.Breaking)>]
let ``output field type changes`` (a: string, b: string, sev: Severity) =
    let k, s, p = single (sprintf "type T { f: %s }" a) (sprintf "type T { f: %s }" b)
    Assert.Equal(ChangeKind.FieldTypeChanged, k)
    Assert.Equal(sev, s)
    Assert.Equal("T.f", p)

[<Theory>]
[<InlineData("String", "String!", Severity.Breaking)>]
[<InlineData("String!", "String", Severity.Safe)>]
[<InlineData("[String!]!", "[String]", Severity.Safe)>]
[<InlineData("[String]", "[String!]", Severity.Breaking)>]
let ``argument and input field type changes`` (a: string, b: string, sev: Severity) =
    Assert.Equal((ChangeKind.ArgumentTypeChanged, sev, "T.f.x"), single (sprintf "type T { f(x: %s): Int }" a) (sprintf "type T { f(x: %s): Int }" b))
    Assert.Equal((ChangeKind.InputFieldTypeChanged, sev, "I.x"), single (sprintf "input I { x: %s }" a) (sprintf "input I { x: %s }" b))

[<Fact>]
let ``required versus optional additions`` () =
    Assert.Equal((ChangeKind.ArgumentAdded, Severity.Breaking, "T.f.x"), single "type T { f: Int }" "type T { f(x: Int!): Int }")
    Assert.Equal((ChangeKind.ArgumentAdded, Severity.Safe, "T.f.x"), single "type T { f: Int }" "type T { f(x: Int! = 1): Int }")
    Assert.Equal((ChangeKind.ArgumentAdded, Severity.Safe, "T.f.x"), single "type T { f: Int }" "type T { f(x: Int): Int }")
    Assert.Equal((ChangeKind.InputFieldAdded, Severity.Breaking, "I.b"), single "input I { a: Int }" "input I { a: Int b: Int! }")
    Assert.Equal((ChangeKind.InputFieldAdded, Severity.Safe, "I.b"), single "input I { a: Int }" "input I { a: Int b: Int }")

[<Fact>]
let ``enum, union and interface changes`` () =
    Assert.Equal((ChangeKind.EnumValueAdded, Severity.Dangerous, "E.C"), single "enum E { A B }" "enum E { A B C }")
    Assert.Equal((ChangeKind.EnumValueRemoved, Severity.Breaking, "E.B"), single "enum E { A B }" "enum E { A }")
    let types = "type A { a: Int } type B { b: Int } "
    Assert.Equal((ChangeKind.UnionMemberAdded, Severity.Dangerous, "U"), single (types + "union U = A") (types + "union U = A | B"))
    Assert.Equal((ChangeKind.UnionMemberRemoved, Severity.Breaking, "U"), single (types + "union U = A | B") (types + "union U = B"))
    let ifaces = "interface I { id: ID } interface J { id: ID } "
    Assert.Equal((ChangeKind.InterfaceAdded, Severity.Dangerous, "T"), single (ifaces + "type T implements I { id: ID }") (ifaces + "type T implements I & J { id: ID }"))
    Assert.Equal((ChangeKind.InterfaceRemoved, Severity.Breaking, "T"), single (ifaces + "type T implements I & J { id: ID }") (ifaces + "type T implements J { id: ID }"))

[<Fact>]
let ``deprecation, description and defaults`` () =
    Assert.Equal((ChangeKind.DeprecationAdded, Severity.Safe, "T.f"), single "type T { f: Int }" "type T { f: Int @deprecated }")
    Assert.Equal((ChangeKind.DeprecationRemoved, Severity.Safe, "T.f"), single "type T { f: Int @deprecated }" "type T { f: Int }")
    Assert.Equal((ChangeKind.DeprecationReasonChanged, Severity.Safe, "T.f"), single "type T { f: Int @deprecated(reason: \"a\") }" "type T { f: Int @deprecated(reason: \"b\") }")
    Assert.Equal((ChangeKind.DescriptionChanged, Severity.Safe, "T.f"), single "type T { \"a\" f: Int }" "type T { \"b\" f: Int }")
    Assert.Equal((ChangeKind.DescriptionChanged, Severity.Safe, "T"), single "\"a\" type T { f: Int }" "\"b\" type T { f: Int }")
    Assert.Equal((ChangeKind.DefaultValueChanged, Severity.Dangerous, "T.f.x"), single "type T { f(x: Int = 1): Int }" "type T { f(x: Int = 2): Int }")
    Assert.Equal((ChangeKind.DirectiveUsageChanged, Severity.Dangerous, "T.f"), single "type T { f: Int }" "type T { f: Int @cost(weight: 2) }")

[<Fact>]
let ``block string descriptions compare by value`` () =
    let a = "\"\"\"\n    Hello\n      world\n    \"\"\"\ntype T { f: Int }"
    let b = "\"\"\"\nHello\n  world\n\"\"\"\ntype T { f: Int }"
    Assert.Empty(schemaDiff a b)

[<Fact>]
let ``directive definitions`` () =
    Assert.Equal((ChangeKind.DirectiveAdded, Severity.Safe, "@a"), single "scalar S" "scalar S directive @a on FIELD")
    Assert.Equal((ChangeKind.DirectiveRemoved, Severity.Breaking, "@a"), single "scalar S directive @a on FIELD" "scalar S")

[<Fact>]
let ``directive definition details`` () =
    let d =
        schemaDiff "directive @a(x: Int) on FIELD | QUERY" "directive @a(x: Int, y: Int!) repeatable on FIELD | MUTATION"
    Assert.Contains((ChangeKind.DirectiveLocationRemoved, Severity.Breaking, "@a"), d)
    Assert.Contains((ChangeKind.DirectiveLocationAdded, Severity.Safe, "@a"), d)
    Assert.Contains((ChangeKind.DirectiveRepeatableChanged, Severity.Safe, "@a"), d)
    Assert.Contains((ChangeKind.ArgumentAdded, Severity.Breaking, "@a.y"), d)
    Assert.Equal(4, d.Length)

[<Fact>]
let ``root type changes`` () =
    let d = schemaDiff "type Query { a: Int } type Q2 { a: Int }" "schema { query: Q2 } type Query { a: Int } type Q2 { a: Int }"
    Assert.Equal<(ChangeKind * Severity * string) list>([ ChangeKind.RootTypeChanged, Severity.Breaking, "schema.query" ], d)

[<Fact>]
let ``extensions merge into their type`` () =
    Assert.Empty(schemaDiff "type T { a: Int b: Int }" "type T { a: Int } extend type T { b: Int }")

[<Fact>]
let ``removing a deprecated field is still breaking`` () =
    let r = GraphQLDiff.DiffSchemas("type T { a: Int b: Int @deprecated }", "type T { a: Int }")
    let c = Array.exactlyOne r.Changes
    Assert.Equal(Severity.Breaking, c.Severity)
    Assert.Contains("deprecated", c.Message)

[<Fact>]
let ``diff result summary`` () =
    let r = GraphQLDiff.DiffSchemas("enum E { A B }", "enum E { A C }")
    Assert.Equal(1, r.BreakingCount)
    Assert.Equal(1, r.DangerousCount)
    Assert.True r.HasBreakingChanges
    Assert.Equal(System.Nullable Severity.Breaking, r.MaxSeverity)

// ---- 쿼리 ----

[<Fact>]
let ``identical queries have no changes`` () =
    let q = "query Q($a: Int = 1) { x(a: $a) { y ...F ... on T { z } } } fragment F on T { w }"
    Assert.Empty(queryDiff q q)

[<Fact>]
let ``selection order and formatting do not matter`` () =
    Assert.Empty(queryDiff "query Q { a b { c d } }" "query Q {\n  b { d, c }\n  a\n}")

[<Fact>]
let ``selection added and removed`` () =
    let d = queryDiff "query Q { a { b c } }" "query Q { a { b d } }"
    Assert.Equal<(ChangeKind * Severity * string) list>(
        [ ChangeKind.SelectionRemoved, Severity.Breaking, "Q.a.c"; ChangeKind.SelectionAdded, Severity.Safe, "Q.a.d" ],
        d
    )

[<Fact>]
let ``alias pointing to a different field`` () =
    Assert.Equal<(ChangeKind * Severity * string) list>(
        [ ChangeKind.SelectionFieldChanged, Severity.Breaking, "Q.x" ],
        queryDiff "query Q { x: a }" "query Q { x: b }"
    )

[<Fact>]
let ``arguments changed`` () =
    Assert.Equal<(ChangeKind * Severity * string) list>(
        [ ChangeKind.SelectionArgumentsChanged, Severity.Dangerous, "Q.a" ],
        queryDiff "query Q { a(first: 10) { b } }" "query Q { a(first: 20) { b } }"
    )

[<Fact>]
let ``variables`` () =
    let d = queryDiff "query Q($a: Int, $b: Int!) { x }" "query Q($a: Int!, $c: String!, $d: Int) { x }"
    Assert.Contains((ChangeKind.VariableTypeChanged, Severity.Breaking, "Q.$a"), d)
    Assert.Contains((ChangeKind.VariableRemoved, Severity.Dangerous, "Q.$b"), d)
    Assert.Contains((ChangeKind.VariableAdded, Severity.Breaking, "Q.$c"), d)
    Assert.Contains((ChangeKind.VariableAdded, Severity.Safe, "Q.$d"), d)
    Assert.Equal(4, d.Length)

[<Fact>]
let ``operations and fragments`` () =
    let d =
        queryDiff
            "query A { x } mutation B { y } fragment F on T { a } fragment G on T { a }"
            "query A { x } query B { y } query C { z } fragment F on U { a }"
    Assert.Contains((ChangeKind.OperationKindChanged, Severity.Breaking, "B"), d)
    Assert.Contains((ChangeKind.OperationAdded, Severity.Safe, "C"), d)
    Assert.Contains((ChangeKind.FragmentTypeConditionChanged, Severity.Breaking, "fragment F"), d)
    Assert.Contains((ChangeKind.FragmentRemoved, Severity.Breaking, "fragment G"), d)
    Assert.Equal(4, d.Length)

[<Fact>]
let ``spreads and inline fragments`` () =
    let d = queryDiff "query Q { a { ...F ... on T { x } } }" "query Q { a { ...G ... on T { x y } } }"
    Assert.Contains((ChangeKind.SelectionRemoved, Severity.Breaking, "Q.a....F"), d)
    Assert.Contains((ChangeKind.SelectionAdded, Severity.Safe, "Q.a....G"), d)
    Assert.Contains((ChangeKind.SelectionAdded, Severity.Safe, "Q.a.... on T.y"), d)
    Assert.Equal(3, d.Length)

[<Fact>]
let ``anonymous operations pair by position`` () =
    Assert.Equal<(ChangeKind * Severity * string) list>(
        [ ChangeKind.SelectionAdded, Severity.Safe, "(anonymous query).b" ],
        queryDiff "{ a }" "{ a b }"
    )

[<Fact>]
let ``documents parsed with different interners are rejected`` () =
    let a = SchemaParser.parse (Interner()) (Source.OfString "scalar A")
    let b = SchemaParser.parse (Interner()) (Source.OfString "scalar A")
    Assert.Throws<System.ArgumentException>(fun () -> SchemaDiff.diff a b |> ignore) |> ignore
