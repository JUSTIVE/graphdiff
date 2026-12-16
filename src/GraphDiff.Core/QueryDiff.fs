namespace GraphDiff.Core

open System
open System.Collections.Generic

/// 두 실행 문서(query·mutation·subscription·fragment)를 비교합니다.
///
/// 심각도는 그 연산의 응답을 쓰는 쪽·변수를 넘기는 쪽 기준입니다.
///   - 응답에서 필드가 빠지거나 같은 키가 다른 필드를 가리키면 Breaking
///   - 인자·디렉티브가 바뀌어 같은 키의 값이 달라질 수 있으면 Dangerous
///   - 필드가 늘기만 하면 Safe
/// 늘어나는 (키, 인덱스) 스택입니다.
[<Sealed>]
type internal KeyStack() =
    let mutable keys: uint64[] = Array.zeroCreate 1024
    let mutable idx: int[] = Array.zeroCreate 1024
    let mutable top = 0

    member _.Keys = keys
    member _.Idx = idx

    member _.Top
        with get () = top
        and set v = top <- v

    member _.Push(key: uint64, index: int) =
        if top = keys.Length then
            Array.Resize(&keys, keys.Length * 2)
            Array.Resize(&idx, idx.Length * 2)
        keys[top] <- key
        idx[top] <- index
        top <- top + 1

module QueryDiff =
    [<Literal>]
    let private OrdinalBits = 30

    let diff (oldDoc: QueryDocument) (newDoc: QueryDocument) : DiffResult =
        if not (obj.ReferenceEquals(oldDoc.Interner, newDoc.Interner)) then
            invalidArg "newDoc" "Both query documents must be parsed with the same Interner"
        let it = oldDoc.Interner
        let out = ChangeSink()
        let n (id: int) = it.GetString id
        let path = ResizeArray<string>()
        let render () = String.Join(".", path)

        let segment (s: Selection) =
            match s.Kind with
            | SelectionKind.Field -> n s.ResponseKey
            | SelectionKind.FragmentSpread -> "..." + n s.Name
            | _ -> if s.Name >= 0 then "... on " + n s.Name else "..."

        let label (s: Selection) =
            match s.Kind with
            | SelectionKind.Field -> if s.Alias >= 0 then $"field '{(n s.Alias)}: {(n s.Name)}'" else $"field '{(n s.Name)}'"
            | SelectionKind.FragmentSpread -> $"fragment spread '...{(n s.Name)}'"
            | _ -> if s.Name >= 0 then $"inline fragment '... on {(n s.Name)}'" else "inline fragment"

        // 선택 집합마다 배열을 새로 만들지 않도록 키·인덱스를 공용 스택에 쌓았다가 내립니다.
        // 재귀가 깊이 우선이라 부모 구간은 자식이 위에 쌓는 동안 그대로 남아 있습니다.
        let st = KeyStack()

        /// 선택 집합 하나를 (종류:2 | 키 id:32 | 순번:30) uint64 로 묶어 스택에 쌓고 그 구간을 정렬합니다.
        /// 같은 키가 여러 번 나오면 순번이 나온 순서를 지켜 줍니다.
        let collect (doc: QueryDocument) (first: int) : struct (int * int) =
            let sels = doc.Selections
            let start = st.Top
            let mutable i = first
            let mutable k = 0
            while i >= 0 do
                let s = sels[i]
                let id = if s.Kind = SelectionKind.Field then s.ResponseKey else s.Name
                st.Push((uint64 s.Kind <<< 62) ||| (uint64 (uint32 id) <<< OrdinalBits) ||| uint64 k, i)
                k <- k + 1
                i <- s.NextSibling
            if k > 1 then Array.Sort(st.Keys, start, k)
            struct (start, k)

        let rec selectionSet (a: int) (b: int) =
            let struct (oa, na) = collect oldDoc a
            let struct (ob, nb) = collect newDoc b
            let ord (key: uint64) = int (key &&& ((1UL <<< OrdinalBits) - 1UL))
            // 재귀 중에 스택 배열이 커져 바뀔 수 있으므로 매번 st.Keys / st.Idx 로 읽습니다.
            let oldSel (i: int) = oldDoc.Selections[st.Idx[oa + ord st.Keys[oa + i]]]
            let newSel (j: int) = newDoc.Selections[st.Idx[ob + ord st.Keys[ob + j]]]
            let mutable i = 0
            let mutable j = 0
            while i < na || j < nb do
                let cmp =
                    if i >= na then 1
                    elif j >= nb then -1
                    else compare (st.Keys[oa + i] >>> OrdinalBits) (st.Keys[ob + j] >>> OrdinalBits)
                if cmp < 0 then
                    let s = oldSel i
                    path.Add(segment s)
                    out.Add(ChangeKind.SelectionRemoved, Severity.Breaking, render (), $"Removed {(label s)}")
                    path.RemoveAt(path.Count - 1)
                    i <- i + 1
                elif cmp > 0 then
                    let s = newSel j
                    path.Add(segment s)
                    out.Add(ChangeKind.SelectionAdded, Severity.Safe, render (), $"Added {(label s)}")
                    path.RemoveAt(path.Count - 1)
                    j <- j + 1
                else
                    let sa = oldSel i
                    let sb = newSel j
                    path.Add(segment sa)
                    if sa.Kind = SelectionKind.Field then
                        if sa.Name <> sb.Name then
                            out.Add(
                                ChangeKind.SelectionFieldChanged,
                                Severity.Breaking,
                                render (),
                                $"Response key '{(n sa.ResponseKey)}' now selects field '{(n sb.Name)}' instead of '{(n sa.Name)}'"
                            )
                        if sa.Arguments <> sb.Arguments then
                            let show id = if id < 0 then "()" else n id
                            out.Add(
                                ChangeKind.SelectionArgumentsChanged,
                                Severity.Dangerous,
                                render (),
                                $"Arguments of {(label sa)} changed from {(show sa.Arguments)} to {(show sb.Arguments)}"
                            )
                    if sa.Directives <> sb.Directives then
                        out.Add(ChangeKind.DirectiveUsageChanged, Severity.Dangerous, render (), $"Directives on {(label sa)} changed")
                    if sa.FirstChild >= 0 || sb.FirstChild >= 0 then selectionSet sa.FirstChild sb.FirstChild
                    path.RemoveAt(path.Count - 1)
                    i <- i + 1
                    j <- j + 1
            st.Top <- oa

        // ---- 변수 ----
        let variables (a: OperationDef) (b: OperationDef) =
            let prefix = render ()
            let vpath (id: int) = prefix + ".$" + n id
            let oldVars = Dictionary<int, VariableDef>()
            for k in a.VariableStart .. a.VariableStart + a.VariableCount - 1 do
                oldVars[oldDoc.Variables[k].Name] <- oldDoc.Variables[k]
            let newNames = HashSet<int>()
            for k in b.VariableStart .. b.VariableStart + b.VariableCount - 1 do
                let vb = newDoc.Variables[k]
                newNames.Add vb.Name |> ignore
                let p = vpath vb.Name
                match oldVars.TryGetValue vb.Name with
                | false, _ ->
                    if vb.Type.IsNonNull && vb.Default < 0 then
                        out.Add(ChangeKind.VariableAdded, Severity.Breaking, p, $"Required variable '${(n vb.Name)}: {(vb.Type.Format it)}' was added")
                    else
                        out.Add(ChangeKind.VariableAdded, Severity.Safe, p, $"Optional variable '${(n vb.Name)}: {(vb.Type.Format it)}' was added")
                | true, va ->
                    if va.Type.Raw <> vb.Type.Raw then
                        let sev = if vb.Type.IsSafeInputChangeFrom va.Type then Severity.Safe else Severity.Breaking
                        out.Add(
                            ChangeKind.VariableTypeChanged,
                            sev,
                            p,
                            $"Variable '${(n vb.Name)}' changed type from '{(va.Type.Format it)}' to '{(vb.Type.Format it)}'"
                        )
                    if va.Default <> vb.Default then
                        let show id = if id < 0 then "(none)" else n id
                        out.Add(ChangeKind.DefaultValueChanged, Severity.Dangerous, p, $"Default of '${(n vb.Name)}' changed from {(show va.Default)} to {(show vb.Default)}")
                    if va.Directives <> vb.Directives then
                        out.Add(ChangeKind.DirectiveUsageChanged, Severity.Dangerous, p, $"Directives on '${(n vb.Name)}' changed")
            for KeyValue(name, _) in oldVars do
                if not (newNames.Contains name) then
                    out.Add(
                        ChangeKind.VariableRemoved,
                        Severity.Dangerous,
                        vpath name,
                        $"Variable '${(n name)}' was removed; callers that still send it may be rejected by strict servers"
                    )

        // ---- 연산 ----
        let kindName (k: OperationKind) =
            match k with
            | OperationKind.Query -> "query"
            | OperationKind.Mutation -> "mutation"
            | _ -> "subscription"

        // 익명 연산은 문서 안 순서로 짝짓습니다. 키: 이름 id, 익명이면 -(순번 + 1).
        let opKeys (doc: QueryDocument) =
            let keys = Array.zeroCreate<int> doc.Operations.Length
            let mutable anon = 0
            for k in 0 .. keys.Length - 1 do
                let o = doc.Operations[k]
                if o.Name >= 0 then
                    keys[k] <- o.Name
                else
                    anon <- anon + 1
                    keys[k] <- -anon
            keys

        let opName (o: OperationDef) (key: int) =
            if o.Name >= 0 then n o.Name
            elif key = -1 then $"(anonymous {(kindName o.Kind)})"
            else $"(anonymous {(kindName o.Kind)} #{-key})"

        let oldKeys = opKeys oldDoc
        let newKeys = opKeys newDoc
        let newOps = Dictionary<int, OperationDef>()
        for k in 0 .. newDoc.Operations.Length - 1 do
            newOps[newKeys[k]] <- newDoc.Operations[k]
        let oldSet = HashSet<int>(oldKeys)

        for k in 0 .. oldDoc.Operations.Length - 1 do
            let a = oldDoc.Operations[k]
            let name = opName a oldKeys[k]
            path.Clear()
            path.Add name
            match newOps.TryGetValue oldKeys[k] with
            | false, _ -> out.Add(ChangeKind.OperationRemoved, Severity.Breaking, name, $"Operation '{name}' was removed")
            | true, b ->
                if a.Kind <> b.Kind then
                    out.Add(ChangeKind.OperationKindChanged, Severity.Breaking, name, $"Operation '{name}' changed from {(kindName a.Kind)} to {(kindName b.Kind)}")
                if a.Directives <> b.Directives then
                    out.Add(ChangeKind.DirectiveUsageChanged, Severity.Dangerous, name, $"Directives on operation '{name}' changed")
                variables a b
                selectionSet a.SelectionSet b.SelectionSet
        for k in 0 .. newDoc.Operations.Length - 1 do
            if not (oldSet.Contains newKeys[k]) then
                let b = newDoc.Operations[k]
                let name = opName b newKeys[k]
                out.Add(ChangeKind.OperationAdded, Severity.Safe, name, $"Operation '{name}' ({(kindName b.Kind)}) was added")

        // ---- 프래그먼트 ----
        let newFrags = Dictionary<int, FragmentDef>()
        for f in newDoc.Fragments do
            newFrags[f.Name] <- f
        let oldFrags = HashSet<int>()
        for a in oldDoc.Fragments do
            oldFrags.Add a.Name |> ignore
            let name = "fragment " + n a.Name
            path.Clear()
            path.Add name
            match newFrags.TryGetValue a.Name with
            | false, _ -> out.Add(ChangeKind.FragmentRemoved, Severity.Breaking, name, $"Fragment '{(n a.Name)}' was removed")
            | true, b ->
                if a.TypeCondition <> b.TypeCondition then
                    out.Add(
                        ChangeKind.FragmentTypeConditionChanged,
                        Severity.Breaking,
                        name,
                        $"Fragment '{(n a.Name)}' changed type condition from '{(n a.TypeCondition)}' to '{(n b.TypeCondition)}'"
                    )
                if a.Directives <> b.Directives then
                    out.Add(ChangeKind.DirectiveUsageChanged, Severity.Dangerous, name, $"Directives on fragment '{(n a.Name)}' changed")
                selectionSet a.SelectionSet b.SelectionSet
        for b in newDoc.Fragments do
            if not (oldFrags.Contains b.Name) then
                let name = "fragment " + n b.Name
                out.Add(ChangeKind.FragmentAdded, Severity.Safe, name, $"Fragment '{(n b.Name)}' on '{(n b.TypeCondition)}' was added")

        out.Finish()
