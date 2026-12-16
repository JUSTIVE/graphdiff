module GraphDiff.Tests.ParserTests

open Xunit
open GraphDiff.Core

let schema (text: string) =
    let it = Interner()
    SchemaParser.parse it (Source.OfString text)

let typeRef (text: string) =
    let it = Interner()
    let doc = SchemaParser.parse it (Source.OfString(sprintf "type T { f: %s }" text))
    doc.Members[0].Type, it

[<Theory>]
[<InlineData("String")>]
[<InlineData("String!")>]
[<InlineData("[String]")>]
[<InlineData("[String!]!")>]
[<InlineData("[[Int!]]!")>]
[<InlineData("[[[ID]!]]")>]
let ``type references round trip through bit packing`` (text: string) =
    let t, it = typeRef text
    Assert.Equal(text, t.Format it)

[<Fact>]
let ``type reference bits`` () =
    let t, _ = typeRef "[[Int!]]!"
    Assert.Equal(2, t.Depth)
    Assert.True(t.IsNonNullAt 0)
    Assert.False(t.IsNonNullAt 1)
    Assert.True(t.IsNonNullAt 2)

[<Fact>]
let ``output and input compatibility rules`` () =
    let it = Interner()
    let doc =
        SchemaParser.parse it (Source.OfString "type T { a: [Int] b: [Int!]! c: [Int]! d: Int e: [String] }")
    let t i = doc.Members[i].Type
    let a, b, c, d, e = t 0, t 1, t 2, t 3, t 4
    // 출력: non-null 을 더하는 건 안전, 빼는 건 깨짐.
    Assert.True(b.IsSafeOutputChangeFrom a)
    Assert.False(a.IsSafeOutputChangeFrom b)
    Assert.True(c.IsSafeOutputChangeFrom a)
    // 입력: 반대.
    Assert.True(a.IsSafeInputChangeFrom b)
    Assert.False(b.IsSafeInputChangeFrom a)
    // 모양(리스트 깊이·이름)이 다르면 어느 쪽도 안전하지 않음.
    Assert.False(d.IsSafeOutputChangeFrom a)
    Assert.False(e.IsSafeInputChangeFrom a)

[<Fact>]
let ``parses all type system definitions`` () =
    let doc =
        schema
            """
            schema { query: Root mutation: M }
            "scalar desc" scalar Date @specifiedBy(url: "x")
            type Root implements A & B @key(fields: "id") {
              "field desc"
              f(a: Int = 1, b: [String!] = ["x", "y"] @deprecated): String @deprecated(reason: "no")
            }
            interface A { id: ID }
            interface B implements A { id: ID }
            union U = | Root | M
            enum E { X Y @deprecated }
            input I { a: Int! = 3, b: I }
            type M { ok: Boolean }
            directive @key(fields: String!) repeatable on OBJECT | INTERFACE
            extend type Root { g: Int }
            extend enum E { Z }
            """
    Assert.Equal(8, doc.Types.Length)
    Assert.Equal(doc.Interner.Intern "Root", doc.QueryType)
    Assert.Equal(doc.Interner.Intern "M", doc.MutationType)
    Assert.Equal(-1, doc.SubscriptionType)
    let root = (doc.FindType "Root").Value
    Assert.Equal(2, root.MemberCount)
    Assert.Equal(2, root.RefCount)
    let f = doc.MembersOf(root) |> Seq.find (fun m -> doc.Interner.GetString m.Name = "f")
    Assert.True f.IsDeprecated
    Assert.Equal("\"no\"", doc.Interner.GetString f.DeprecationReason)
    Assert.Equal(2, f.ArgCount)
    let e = (doc.FindType "E").Value
    Assert.Equal(3, e.MemberCount)
    let d = doc.Directives[0]
    Assert.True d.Repeatable
    Assert.Equal(2, System.Numerics.BitOperations.PopCount d.Locations)

[<Fact>]
let ``default values are normalized`` () =
    let doc = schema "type T { a(x: In = {a: 1, b: [1, 2]}): Int b(x: In = { a:1 b:[1 2] }): Int }"
    Assert.Equal(doc.Arguments[0].Default, doc.Arguments[1].Default)

[<Fact>]
let ``implicit root types`` () =
    let doc = schema "type Query { a: Int } type Mutation { b: Int }"
    Assert.Equal(doc.Interner.Intern "Query", doc.QueryType)
    Assert.Equal(doc.Interner.Intern "Mutation", doc.MutationType)

[<Theory>]
[<InlineData("type A { a: Int } type A { b: Int }", "Duplicate type")>]
[<InlineData("type A { a: Int a: String }", "Duplicate member")>]
[<InlineData("type A { a: Int } extend input A { b: Int }", "already defined")>]
[<InlineData("query { a }", "Executable definitions")>]
[<InlineData("type A { a: [[[[[[[[[[[[[[[[Int]]]]]]]]]]]]]]]] }", "too deep")>]
[<InlineData("directive @a on NOWHERE", "Unknown directive location")>]
[<InlineData("type A { a Int }", "Expected ':'")>]
[<InlineData("type A { a: Int", "Unterminated")>]
let ``schema errors`` (text: string, expected: string) =
    let e = Assert.Throws<GraphQLSyntaxException>(fun () -> schema text |> ignore)
    Assert.Contains(expected, e.Message)

[<Fact>]
let ``parses executable documents`` () =
    let it = Interner()
    let doc =
        QueryParser.parse
            it
            (Source.OfString
                """
                query Q($id: ID!, $n: Int = 5) @live {
                  u: user(id: $id) { id ...F ... on Admin { level } ... @include(if: true) { x } }
                }
                { anonymous }
                fragment F on User { name }
                """)
    Assert.Equal(2, doc.Operations.Length)
    Assert.Equal(1, doc.Fragments.Length)
    Assert.Equal(2, doc.Variables.Length)
    let q = doc.Operations[0]
    let user = doc.Selections[q.SelectionSet]
    Assert.Equal("u", it.GetString user.Alias)
    Assert.Equal("user", it.GetString user.Name)
    Assert.Equal("(id:$id)", it.GetString user.Arguments)
    let mutable count = 0
    let mutable c = user.FirstChild
    while c >= 0 do
        count <- count + 1
        c <- doc.Selections[c].NextSibling
    Assert.Equal(4, count)

[<Theory>]
[<InlineData("type A { a: Int }", "Type system definitions")>]
[<InlineData("query { }", "cannot be empty")>]
[<InlineData("query Q { a } query Q { b }", "Duplicate operation")>]
[<InlineData("fragment F { a }", "Expected 'on'")>]
let ``query errors`` (text: string, expected: string) =
    let e = Assert.Throws<GraphQLSyntaxException>(fun () -> QueryParser.parse (Interner()) (Source.OfString text) |> ignore)
    Assert.Contains(expected, e.Message)

[<Fact>]
let ``padded interning agrees with plain interning`` () =
    let rng = System.Random 99
    let alphabet = "abcXYZ_019"
    for _ in 1..5000 do
        let it = Interner()
        let words = [ for _ in 1..20 -> System.String(Array.init (rng.Next(0, 40)) (fun _ -> alphabet[rng.Next alphabet.Length])) ]
        // 반은 Intern 으로, 반은 InternPadded 로 넣은 뒤 서로 찾아 같은 id 인지 봅니다.
        for w in words do
            let src = Source.OfString w
            let a = if rng.Next 2 = 0 then it.Intern w else it.InternPadded(src.Bytes, 0, src.Length)
            Assert.Equal(a, it.InternPadded(src.Bytes, 0, src.Length))
            Assert.Equal(a, it.Intern w)
            Assert.Equal(w, it.GetString a)
