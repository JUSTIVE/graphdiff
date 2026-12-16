namespace GraphDiff.Core

open System.Collections.Generic

type OperationKind =
    | Query = 0
    | Mutation = 1
    | Subscription = 2

type SelectionKind =
    | Field = 0
    | FragmentSpread = 1
    | InlineFragment = 2

/// 선택 하나입니다. 자식·형제를 인덱스 연결 리스트로 담아 트리 전체가 배열 하나에 들어갑니다.
[<Struct>]
type Selection =
    { Kind: SelectionKind
      /// 필드 별칭 id. 없으면 -1.
      Alias: int
      /// 필드 이름, 프래그먼트 이름, 또는 인라인 프래그먼트의 타입 조건(없으면 -1).
      Name: int
      /// 정규화한 인자 id. 없으면 -1.
      Arguments: int
      Directives: int
      FirstChild: int
      NextSibling: int }

    /// 응답에서 이 필드가 놓이는 키(별칭이 있으면 별칭).
    member s.ResponseKey = if s.Alias >= 0 then s.Alias else s.Name

[<Struct>]
type VariableDef =
    { Name: int
      Type: TypeRef
      Default: int
      Directives: int }

[<Struct>]
type OperationDef =
    { Kind: OperationKind
      /// 익명 연산이면 -1.
      Name: int
      VariableStart: int
      VariableCount: int
      Directives: int
      SelectionSet: int }

[<Struct>]
type FragmentDef =
    { Name: int
      TypeCondition: int
      Directives: int
      SelectionSet: int }

type QueryDocument =
    { Interner: Interner
      Operations: OperationDef[]
      Fragments: FragmentDef[]
      Variables: VariableDef[]
      Selections: Selection[]
      TokenCount: int }

module QueryParser =
    [<Literal>]
    let MaxDepth = 512

    /// ranges 가 ValueSome 이면 그 토큰 범위의 정의만 파싱합니다(나머지는 건너뜀).
    let internal parseCore (interner: Interner) (src: Source) (tokens: TokenBuffer) (ranges: struct (int * int)[] voption) : QueryDocument =
        let c = Cursor(src, tokens, interner)
        // 배열 크기는 실제로 파싱할 토큰 수로 어림합니다(일부만 파싱할 때 문서 전체 크기로 잡지 않도록).
        let work =
            match ranges with
            | ValueNone -> tokens.Count
            | ValueSome rs -> rs |> Array.sumBy (fun struct (s, e) -> e - s)
        let sels = ResizeArray<Selection>(work / 3 + 4)
        let ops = ResizeArray<OperationDef>()
        let frags = ResizeArray<FragmentDef>()
        let vars = ResizeArray<VariableDef>()

        let rec selectionSet (depth: int) : int =
            if depth > MaxDepth then c.Fail "Selection set nesting is too deep"
            c.Expect TokenKind.BraceL
            let mutable first = -1
            let mutable prev = -1
            while c.Kind <> TokenKind.BraceR do
                if c.Kind = TokenKind.Eof then c.Fail "Unterminated selection set"
                let idx = selection depth
                if prev >= 0 then sels[prev] <- { sels[prev] with NextSibling = idx } else first <- idx
                prev <- idx
            if first < 0 then c.Fail "Selection set cannot be empty"
            c.Advance()
            first

        and selection (depth: int) : int =
            let item =
                if c.Skip TokenKind.Spread then
                    if c.Kind = TokenKind.Name && not (c.IsKeyword Kw.On) then
                        let name = c.Name()
                        let struct (d, _, _) = c.Directives false
                        { Kind = SelectionKind.FragmentSpread
                          Alias = -1
                          Name = name
                          Arguments = -1
                          Directives = d
                          FirstChild = -1
                          NextSibling = -1 }
                    else
                        let cond =
                            if c.IsKeyword Kw.On then
                                c.Advance()
                                c.Name()
                            else
                                -1
                        let struct (d, _, _) = c.Directives false
                        let children = selectionSet (depth + 1)
                        { Kind = SelectionKind.InlineFragment
                          Alias = -1
                          Name = cond
                          Arguments = -1
                          Directives = d
                          FirstChild = children
                          NextSibling = -1 }
                else
                    let first = c.Name()
                    let alias, name = if c.Skip TokenKind.Colon then first, c.Name() else -1, first
                    let a = c.Arguments()
                    let struct (d, _, _) = c.Directives false
                    let children = if c.Kind = TokenKind.BraceL then selectionSet (depth + 1) else -1
                    { Kind = SelectionKind.Field
                      Alias = alias
                      Name = name
                      Arguments = a
                      Directives = d
                      FirstChild = children
                      NextSibling = -1 }
            sels.Add item
            sels.Count - 1

        let variables () : struct (int * int) =
            let start = vars.Count
            if c.Skip TokenKind.ParenL then
                while c.Kind <> TokenKind.ParenR do
                    if c.Kind = TokenKind.Eof then c.Fail "Unterminated variable definitions"
                    c.Expect TokenKind.Dollar
                    let name = c.Name()
                    c.Expect TokenKind.Colon
                    let ty = c.Type()
                    let def = if c.Skip TokenKind.Equals then c.Value() else -1
                    let struct (d, _, _) = c.Directives false
                    vars.Add { Name = name; Type = ty; Default = def; Directives = d }
                c.Advance()
            struct (start, vars.Count - start)

        let definition () =
            if c.Kind = TokenKind.BraceL then
                let ss = selectionSet 0
                ops.Add
                    { Kind = OperationKind.Query
                      Name = -1
                      VariableStart = vars.Count
                      VariableCount = 0
                      Directives = -1
                      SelectionSet = ss }
            elif c.IsKeyword Kw.Query || c.IsKeyword Kw.Mutation || c.IsKeyword Kw.Subscription then
                let kind =
                    if c.IsKeyword Kw.Query then OperationKind.Query
                    elif c.IsKeyword Kw.Mutation then OperationKind.Mutation
                    else OperationKind.Subscription
                c.Advance()
                let name = if c.Kind = TokenKind.Name then c.Name() else -1
                let struct (vs, vc) = variables ()
                let struct (d, _, _) = c.Directives false
                let ss = selectionSet 0
                ops.Add
                    { Kind = kind
                      Name = name
                      VariableStart = vs
                      VariableCount = vc
                      Directives = d
                      SelectionSet = ss }
            elif c.IsKeyword Kw.Fragment then
                c.Advance()
                let name = c.Name()
                c.ExpectKeyword Kw.On
                let cond = c.Name()
                let struct (d, _, _) = c.Directives false
                let ss = selectionSet 0
                frags.Add
                    { Name = name
                      TypeCondition = cond
                      Directives = d
                      SelectionSet = ss }
            elif c.Kind = TokenKind.String || c.Kind = TokenKind.BlockString || c.IsKeyword Kw.Type
                 || c.IsKeyword Kw.Schema || c.IsKeyword Kw.Extend || c.IsKeyword Kw.Input
                 || c.IsKeyword Kw.Enum || c.IsKeyword Kw.Interface || c.IsKeyword Kw.Union
                 || c.IsKeyword Kw.Scalar || c.IsKeyword Kw.Directive then
                c.Fail "Type system definitions are not allowed in an executable document"
            else
                c.Fail($"Unexpected {(c.Describe())}")

        match ranges with
        | ValueNone ->
            while c.Kind <> TokenKind.Eof do
                definition ()
        | ValueSome rs ->
            for struct (s, e) in rs do
                c.Index <- s
                definition ()
                if c.Index <> e then c.Fail "Definition boundary mismatch between skim and parse"

        let seen = HashSet<int>()
        for o in ops do
            if o.Name >= 0 && not (seen.Add o.Name) then
                raise (src.Error($"Duplicate operation name '{(interner.GetString o.Name)}'", 0))
        seen.Clear()
        for f in frags do
            if not (seen.Add f.Name) then
                raise (src.Error($"Duplicate fragment name '{(interner.GetString f.Name)}'", 0))

        { Interner = interner
          Operations = ops.ToArray()
          Fragments = frags.ToArray()
          Variables = vars.ToArray()
          Selections = sels.ToArray()
          TokenCount = tokens.Count }

    let parseTokens (interner: Interner) (src: Source) (tokens: TokenBuffer) : QueryDocument =
        parseCore interner src tokens ValueNone

    /// 다른 인터너로 파싱한 문서의 id 를 target 인터너 id 로 바꿉니다. 쿼리 diff 는 이름 id 순서에 기대지
    /// 않으므로(선택 집합은 diff 때 정렬, 연산·변수는 사전) 다시 정렬할 필요가 없습니다.
    let internal remap (doc: QueryDocument) (target: Interner) : QueryDocument =
        let from = doc.Interner
        let map = Array.init from.Count (fun id -> target.InternFrom(from, id))
        let inline id (x: int) = if x < 0 then x else map[x]
        { doc with
            Interner = target
            Operations = doc.Operations |> Array.map (fun o -> { o with Name = id o.Name; Directives = id o.Directives })
            Fragments =
                doc.Fragments
                |> Array.map (fun f -> { f with Name = id f.Name; TypeCondition = id f.TypeCondition; Directives = id f.Directives })
            Variables =
                doc.Variables
                |> Array.map (fun v ->
                    { v with
                        Name = id v.Name
                        Type = TypeRef.Create(map[v.Type.NameId], v.Type.Depth, v.Type.NonNullBits)
                        Default = id v.Default
                        Directives = id v.Directives })
            Selections =
                doc.Selections
                |> Array.map (fun s ->
                    { s with
                        Alias = id s.Alias
                        Name = id s.Name
                        Arguments = id s.Arguments
                        Directives = id s.Directives }) }

    let parse (interner: Interner) (src: Source) : QueryDocument =
        use tokens = Lexer.tokenize src
        parseTokens interner src tokens
