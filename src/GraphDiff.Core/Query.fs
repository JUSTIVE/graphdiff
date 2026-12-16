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

    let parseTokens (interner: Interner) (src: Source) (tokens: TokenBuffer) : QueryDocument =
        let c = Cursor(src, tokens, interner)
        let sels = ResizeArray<Selection>(tokens.Count / 3 + 4)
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

        while c.Kind <> TokenKind.Eof do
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

    let parse (interner: Interner) (src: Source) : QueryDocument =
        use tokens = Lexer.tokenize src
        parseTokens interner src tokens
