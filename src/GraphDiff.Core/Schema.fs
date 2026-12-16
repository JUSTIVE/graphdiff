namespace GraphDiff.Core

open System
open System.Collections.Generic

[<Flags>]
type MemberFlags =
    | None = 0u
    | Deprecated = 1u

/// 필드·입력 필드·enum 값·인자를 모두 이 모양 하나로 담습니다.
/// 이름·기본값·디렉티브는 인터너 id 이고 없으면 -1, 설명은 64비트 해시이고 없으면 0 입니다.
[<Struct>]
type MemberDef =
    { Name: int
      /// enum 값에는 의미가 없습니다.
      Type: TypeRef
      /// 설명의 64비트 해시. 없으면 0.
      Description: uint64
      /// 정규화한 기본값 id. 없으면 -1.
      Default: int
      /// `@deprecated` 를 뺀 디렉티브들을 정규화한 id. 없으면 -1.
      Directives: int
      /// `@deprecated(reason:)` 의 값 id. reason 이 없으면 -1.
      DeprecationReason: int
      Flags: MemberFlags
      /// Arguments 배열의 범위입니다. 필드만 씁니다.
      ArgStart: int
      ArgCount: int }

    member m.IsDeprecated = m.Flags.HasFlag MemberFlags.Deprecated
    /// 인자·입력 필드에서 값을 꼭 줘야 하는지(바깥이 `!` 이고 기본값이 없음).
    member m.IsRequired = m.Type.IsNonNull && m.Default < 0

[<Struct>]
type TypeDef =
    { Kind: TypeKind
      Name: int
      /// 설명의 64비트 해시. 없으면 0.
      Description: uint64
      Directives: int
      /// Members 배열의 범위. 이름 id 순으로 정렬돼 있습니다.
      MemberStart: int
      MemberCount: int
      /// References 배열의 범위. object·interface 는 구현한 인터페이스, union 은 멤버 타입입니다. id 순 정렬.
      RefStart: int
      RefCount: int }

[<Struct>]
type DirectiveDef =
    { Name: int
      Description: uint64
      /// 디렉티브 위치 19개를 비트 하나씩 담습니다(Kw.LocationBase 순).
      Locations: uint32
      Repeatable: bool
      ArgStart: int
      ArgCount: int }

/// 파싱한 SDL 문서입니다. 모든 정의가 연속 배열에 담겨 있습니다.
type SchemaDocument =
    { Interner: Interner
      Types: TypeDef[]
      Members: MemberDef[]
      Arguments: MemberDef[]
      References: int[]
      Directives: DirectiveDef[]
      /// 루트 연산 타입의 이름 id. 없으면 -1.
      QueryType: int
      MutationType: int
      SubscriptionType: int
      TokenCount: int }

    member d.FindType(name: string) =
        let id = d.Interner.Intern name
        d.Types |> Array.tryFind (fun t -> t.Name = id)

    member d.MembersOf(t: TypeDef) = ArraySegment<MemberDef>(d.Members, t.MemberStart, t.MemberCount)
    member d.ArgumentsOf(m: MemberDef) = ArraySegment<MemberDef>(d.Arguments, m.ArgStart, m.ArgCount)

/// 파싱 중인 타입 하나. 멤버·참조는 전역 배열의 범위로만 들고 있습니다.
/// `extend` 로 범위가 둘 이상이 될 때만 Extra 목록을 만듭니다.
[<Sealed>]
type internal TypeBuilder(kind: TypeKind, name: int, defined: bool, offset: int) =
    member val Kind = kind with get, set
    member _.Name = name
    member _.Offset = offset
    member val Defined = defined with get, set
    member val Description = 0UL with get, set
    member val Directives = -1 with get, set
    member val MemberStart = 0 with get, set
    member val MemberCount = 0 with get, set
    member val RefStart = 0 with get, set
    member val RefCount = 0 with get, set
    member val ExtraMembers: ResizeArray<struct (int * int)> = null with get, set
    member val ExtraRefs: ResizeArray<struct (int * int)> = null with get, set

    member tb.AddMembers(start: int, count: int) =
        if count > 0 then
            if tb.MemberCount = 0 then
                tb.MemberStart <- start
                tb.MemberCount <- count
            else
                if isNull tb.ExtraMembers then tb.ExtraMembers <- ResizeArray()
                tb.ExtraMembers.Add(struct (start, count))

    member tb.AddRefs(start: int, count: int) =
        if count > 0 then
            if tb.RefCount = 0 then
                tb.RefStart <- start
                tb.RefCount <- count
            else
                if isNull tb.ExtraRefs then tb.ExtraRefs <- ResizeArray()
                tb.ExtraRefs.Add(struct (start, count))

module SchemaParser =
    let private byName =
        { new IComparer<MemberDef> with
            member _.Compare(a, b) = compare a.Name b.Name }

    let private kindName (k: TypeKind) =
        match k with
        | TypeKind.Scalar -> "scalar"
        | TypeKind.Object -> "type"
        | TypeKind.Interface -> "interface"
        | TypeKind.Union -> "union"
        | TypeKind.Enum -> "enum"
        | _ -> "input"

    /// ranges 가 ValueSome 이면 그 토큰 범위의 정의만 파싱합니다(나머지는 건너뜀).
    /// 그때 루트 타입 기본값(Query·Mutation·Subscription 타입이 있는지)은 rootTypesPresent 로 받습니다.
    let internal parseCore
        (interner: Interner)
        (src: Source)
        (tokens: TokenBuffer)
        (ranges: struct (int * int)[] voption)
        (rootTypesPresent: struct (bool * bool * bool) voption)
        : SchemaDocument =
        let c = Cursor(src, tokens, interner)
        let types = ResizeArray<TypeBuilder>()
        let lookup = Dictionary<int, TypeBuilder>()
        // 멤버·인자는 전역 배열 하나에 이어 붙입니다. 토큰 수로 크기를 어림해 키우며 복사하는 일을 줄입니다.
        let work =
            match ranges with
            | ValueNone -> tokens.Count
            | ValueSome rs -> rs |> Array.sumBy (fun struct (s, e) -> e - s)
        let members = ResizeArray<MemberDef>(work / 8 + 16)
        let args = ResizeArray<MemberDef>(work / 32 + 16)
        let refs = ResizeArray<int>()
        let directives = ResizeArray<DirectiveDef>()
        let directiveNames = HashSet<int>()
        let roots = [| -1; -1; -1 |]
        let hasSchema = ref false

        let mergeDirectives (tb: TypeBuilder) (d: int) =
            if d >= 0 then
                if tb.Directives < 0 then
                    tb.Directives <- d
                else
                    let a = interner.GetBytes(tb.Directives).ToArray()
                    let b = interner.GetBytes(d).ToArray()
                    let joined = Array.append a b
                    tb.Directives <- interner.Intern(joined, 0, joined.Length)

        let typeFor (kind: TypeKind) (isExtension: bool) =
            let offset = c.Offset
            let name = c.Name()
            match lookup.TryGetValue name with
            | true, tb ->
                if tb.Kind <> kind then
                    raise (src.Error($"'{(interner.GetString name)}' is already defined as {(kindName tb.Kind)}", offset))
                if not isExtension then
                    if tb.Defined then
                        raise (src.Error($"Duplicate type definition '{(interner.GetString name)}'", offset))
                    tb.Defined <- true
                tb
            | _ ->
                let tb = TypeBuilder(kind, name, not isExtension, offset)
                types.Add tb
                lookup[name] <- tb
                tb

        let inputValue () : MemberDef =
            let desc = c.Description()
            let name = c.Name()
            c.Expect TokenKind.Colon
            let ty = c.Type()
            let def = if c.Skip TokenKind.Equals then c.Value() else -1
            let struct (d, dep, reason) = c.Directives true
            { Name = name
              Type = ty
              Description = desc
              Default = def
              Directives = d
              DeprecationReason = reason
              Flags = (if dep then MemberFlags.Deprecated else MemberFlags.None)
              ArgStart = 0
              ArgCount = 0 }

        let argumentsDef () : struct (int * int) =
            let start = args.Count
            if c.Skip TokenKind.ParenL then
                while c.Kind <> TokenKind.ParenR do
                    if c.Kind = TokenKind.Eof then c.Fail "Unterminated argument list"
                    args.Add(inputValue ())
                c.Advance()
                // 인자 순서는 의미가 없으므로 이름 id 순으로 정렬해 diff 에서 merge-join 합니다.
                let count = args.Count - start
                if count > 1 then args.Sort(start, count, byName)
            struct (start, args.Count - start)

        let fieldDef () : MemberDef =
            let desc = c.Description()
            let name = c.Name()
            let struct (aStart, aCount) = argumentsDef ()
            c.Expect TokenKind.Colon
            let ty = c.Type()
            let struct (d, dep, reason) = c.Directives true
            { Name = name
              Type = ty
              Description = desc
              Default = -1
              Directives = d
              DeprecationReason = reason
              Flags = (if dep then MemberFlags.Deprecated else MemberFlags.None)
              ArgStart = aStart
              ArgCount = aCount }

        let enumValue () : MemberDef =
            let desc = c.Description()
            let name = c.Name()
            let struct (d, dep, reason) = c.Directives true
            { Name = name
              Type = TypeRef(0UL)
              Description = desc
              Default = -1
              Directives = d
              DeprecationReason = reason
              Flags = (if dep then MemberFlags.Deprecated else MemberFlags.None)
              ArgStart = 0
              ArgCount = 0 }

        let block (tb: TypeBuilder) (item: unit -> MemberDef) =
            if c.Skip TokenKind.BraceL then
                let start = members.Count
                while c.Kind <> TokenKind.BraceR do
                    if c.Kind = TokenKind.Eof then c.Fail "Unterminated definition body"
                    members.Add(item ())
                c.Advance()
                tb.AddMembers(start, members.Count - start)

        let implements (tb: TypeBuilder) =
            if c.IsKeyword Kw.Implements then
                c.Advance()
                let start = refs.Count
                c.Skip TokenKind.Amp |> ignore
                refs.Add(c.Name())
                while c.Skip TokenKind.Amp do
                    refs.Add(c.Name())
                tb.AddRefs(start, refs.Count - start)

        let setDesc (tb: TypeBuilder) (desc: uint64) =
            if desc <> 0UL then tb.Description <- desc

        let typeDirectives (tb: TypeBuilder) =
            let struct (d, _, _) = c.Directives false
            mergeDirectives tb d

        let definition () =
            let desc = c.Description()
            if c.Kind <> TokenKind.Name then c.Fail($"Expected definition, found {(c.Describe())}")
            let ext = c.IsKeyword Kw.Extend
            if ext then
                if desc <> 0UL then c.Fail "Extensions cannot have a description"
                c.Advance()
            if c.IsKeyword Kw.Schema then
                c.Advance()
                hasSchema.Value <- true
                c.Directives false |> ignore
                if c.Kind = TokenKind.BraceL || not ext then
                    c.Expect TokenKind.BraceL
                    while c.Kind <> TokenKind.BraceR do
                        let slot =
                            if c.IsKeyword Kw.Query then 0
                            elif c.IsKeyword Kw.Mutation then 1
                            elif c.IsKeyword Kw.Subscription then 2
                            else c.Fail($"Expected operation type, found {(c.Describe())}")
                        c.Advance()
                        c.Expect TokenKind.Colon
                        roots[slot] <- c.Name()
                    c.Advance()
            elif c.IsKeyword Kw.Scalar then
                c.Advance()
                let tb = typeFor TypeKind.Scalar ext
                setDesc tb desc
                typeDirectives tb
            elif c.IsKeyword Kw.Type || c.IsKeyword Kw.Interface then
                let kind = if c.IsKeyword Kw.Type then TypeKind.Object else TypeKind.Interface
                c.Advance()
                let tb = typeFor kind ext
                setDesc tb desc
                implements tb
                typeDirectives tb
                block tb fieldDef
            elif c.IsKeyword Kw.Union then
                c.Advance()
                let tb = typeFor TypeKind.Union ext
                setDesc tb desc
                typeDirectives tb
                if c.Skip TokenKind.Equals then
                    let start = refs.Count
                    c.Skip TokenKind.Pipe |> ignore
                    refs.Add(c.Name())
                    while c.Skip TokenKind.Pipe do
                        refs.Add(c.Name())
                    tb.AddRefs(start, refs.Count - start)
            elif c.IsKeyword Kw.Enum then
                c.Advance()
                let tb = typeFor TypeKind.Enum ext
                setDesc tb desc
                typeDirectives tb
                block tb enumValue
            elif c.IsKeyword Kw.Input then
                c.Advance()
                let tb = typeFor TypeKind.InputObject ext
                setDesc tb desc
                typeDirectives tb
                block tb inputValue
            elif c.IsKeyword Kw.Directive && not ext then
                c.Advance()
                c.Expect TokenKind.At
                let offset = c.Offset
                let name = c.Name()
                if not (directiveNames.Add name) then
                    raise (src.Error($"Duplicate directive definition '@{(interner.GetString name)}'", offset))
                let struct (aStart, aCount) = argumentsDef ()
                let repeatable = c.IsKeyword Kw.Repeatable
                if repeatable then c.Advance()
                c.ExpectKeyword Kw.On
                c.Skip TokenKind.Pipe |> ignore
                let mutable locations = 0u
                let mutable more = true
                while more do
                    let offset = c.Offset
                    let id = c.Name()
                    if id < Kw.LocationBase || id >= Kw.LocationBase + Kw.LocationCount then
                        raise (src.Error($"Unknown directive location '{(interner.GetString id)}'", offset))
                    locations <- locations ||| (1u <<< (id - Kw.LocationBase))
                    more <- c.Skip TokenKind.Pipe
                directives.Add
                    { Name = name
                      Description = desc
                      Locations = locations
                      Repeatable = repeatable
                      ArgStart = aStart
                      ArgCount = aCount }
            elif c.IsKeyword Kw.Query || c.IsKeyword Kw.Mutation || c.IsKeyword Kw.Subscription || c.IsKeyword Kw.Fragment then
                c.Fail "Executable definitions are not allowed in a schema document"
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

        // ---- 굳히기 ----
        // 1) extend 로 범위가 여럿인 타입만 범위를 배열 끝에 한데 모읍니다(대부분의 타입은 그대로).
        let gather (list: ResizeArray<'T>) (start: int) (count: int) (extra: ResizeArray<struct (int * int)>) =
            let s = list.Count
            for k in start .. start + count - 1 do
                list.Add list[k]
            for struct (es, ec) in extra do
                for k in es .. es + ec - 1 do
                    list.Add list[k]
            struct (s, list.Count - s)
        for tb in types do
            if not (isNull tb.ExtraMembers) then
                let struct (s, n) = gather members tb.MemberStart tb.MemberCount tb.ExtraMembers
                tb.MemberStart <- s
                tb.MemberCount <- n
            if not (isNull tb.ExtraRefs) then
                let struct (s, n) = gather refs tb.RefStart tb.RefCount tb.ExtraRefs
                tb.RefStart <- s
                tb.RefCount <- n
        // 2) 범위마다 이름 id 순으로 제자리 정렬합니다. diff 가 merge-join 할 수 있게.
        let memberArr = members.ToArray()
        let refArr = refs.ToArray()
        let typeDefs = Array.zeroCreate<TypeDef> types.Count
        for ti in 0 .. types.Count - 1 do
            let tb = types[ti]
            let ms = tb.MemberStart
            let me = ms + tb.MemberCount
            if tb.MemberCount > 1 then
                Array.Sort(memberArr, ms, tb.MemberCount, byName)
                for k in ms + 1 .. me - 1 do
                    if memberArr[k].Name = memberArr[k - 1].Name then
                        raise (
                            src.Error(
                                $"Duplicate member '{(interner.GetString tb.Name)}.{(interner.GetString memberArr[k].Name)}'",
                                tb.Offset
                            )
                        )
            // 참조는 정렬 뒤 중복을 빼고 앞으로 당깁니다.
            let mutable rc = tb.RefCount
            if rc > 1 then
                let rs = tb.RefStart
                Array.Sort(refArr, rs, rc)
                let mutable w = rs + 1
                for k in rs + 1 .. rs + rc - 1 do
                    if refArr[k] <> refArr[w - 1] then
                        refArr[w] <- refArr[k]
                        w <- w + 1
                rc <- w - rs
            typeDefs[ti] <-
                { Kind = tb.Kind
                  Name = tb.Name
                  Description = tb.Description
                  Directives = tb.Directives
                  MemberStart = ms
                  MemberCount = tb.MemberCount
                  RefStart = tb.RefStart
                  RefCount = rc }

        if not hasSchema.Value then
            let struct (q, m, sub) =
                match rootTypesPresent with
                | ValueSome flags -> flags
                | ValueNone -> struct (lookup.ContainsKey Kw.QueryType, lookup.ContainsKey Kw.MutationType, lookup.ContainsKey Kw.SubscriptionType)
            if q then roots[0] <- Kw.QueryType
            if m then roots[1] <- Kw.MutationType
            if sub then roots[2] <- Kw.SubscriptionType

        { Interner = interner
          Types = typeDefs
          Members = memberArr
          Arguments = args.ToArray()
          References = refArr
          Directives = directives.ToArray()
          QueryType = roots[0]
          MutationType = roots[1]
          SubscriptionType = roots[2]
          TokenCount = tokens.Count }

    /// 다른 인터너로 파싱한 문서의 id 를 target 인터너 id 로 바꿉니다.
    /// 두 문서를 다른 스레드에서 따로 파싱한 뒤 diff 하려고 씁니다.
    let internal remap (doc: SchemaDocument) (target: Interner) : SchemaDocument =
        let from = doc.Interner
        let map = Array.init from.Count (fun id -> target.InternFrom(from, id))
        let inline id (x: int) = if x < 0 then x else map[x]
        let ty (t: TypeRef) = TypeRef.Create(map[t.NameId], t.Depth, t.NonNullBits)
        let mem (m: MemberDef) =
            { m with
                Name = map[m.Name]
                Type = ty m.Type
                Default = id m.Default
                Directives = id m.Directives
                DeprecationReason = id m.DeprecationReason }
        let members = Array.map mem doc.Members
        let args = Array.map mem doc.Arguments
        let refs = Array.map (fun r -> map[r]) doc.References
        // diff 는 범위마다 이름 id 순 정렬을 전제로 merge-join 하므로, id 가 바뀐 만큼 다시 정렬합니다.
        let sortRange (arr: MemberDef[]) (start: int) (count: int) =
            if count > 1 then Array.Sort(arr, start, count, byName)
        for t in doc.Types do
            sortRange members t.MemberStart t.MemberCount
            if t.RefCount > 1 then Array.Sort(refs, t.RefStart, t.RefCount)
        for m in members do
            sortRange args m.ArgStart m.ArgCount
        for d in doc.Directives do
            sortRange args d.ArgStart d.ArgCount
        { doc with
            Interner = target
            Types = doc.Types |> Array.map (fun t -> { t with Name = map[t.Name]; Directives = id t.Directives })
            Members = members
            Arguments = args
            References = refs
            Directives = doc.Directives |> Array.map (fun d -> { d with Name = map[d.Name] })
            QueryType = id doc.QueryType
            MutationType = id doc.MutationType
            SubscriptionType = id doc.SubscriptionType }

    let parseTokens (interner: Interner) (src: Source) (tokens: TokenBuffer) : SchemaDocument =
        parseCore interner src tokens ValueNone ValueNone

    let parse (interner: Interner) (src: Source) : SchemaDocument =
        use tokens = Lexer.tokenize src
        parseTokens interner src tokens
