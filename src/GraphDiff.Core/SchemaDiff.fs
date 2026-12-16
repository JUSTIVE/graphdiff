namespace GraphDiff.Core

open System
open System.Collections.Generic

/// 두 SDL 문서를 비교합니다. 두 문서는 같은 Interner 로 파싱해야 합니다.
///
/// 이름이 모두 int id 이므로 타입 찾기는 id 로 바로 가는 배열 하나, 멤버·인자·참조 비교는
/// id 순 정렬 배열의 merge-join 입니다. 타입 수 T, 멤버 수 M 에 대해 O(T + M) 입니다.
module SchemaDiff =
    type private Role =
        | Field
        | InputField
        | Argument
        | EnumValue

    let private roleName =
        function
        | Field -> "Field"
        | InputField -> "Input field"
        | Argument -> "Argument"
        | EnumValue -> "Enum value"

    let private kindLabel (k: TypeKind) =
        match k with
        | TypeKind.Scalar -> "scalar"
        | TypeKind.Object -> "object type"
        | TypeKind.Interface -> "interface"
        | TypeKind.Union -> "union"
        | TypeKind.Enum -> "enum"
        | _ -> "input object"

    let private locationName (bit: int) = Kw.All[Kw.LocationBase + bit]

    let diff (oldDoc: SchemaDocument) (newDoc: SchemaDocument) : DiffResult =
        if not (obj.ReferenceEquals(oldDoc.Interner, newDoc.Interner)) then
            invalidArg "newDoc" "Both schema documents must be parsed with the same Interner"
        let it = oldDoc.Interner
        let out = ChangeSink()
        let n (id: int) = it.GetString id
        let fmt (t: TypeRef) = t.Format it

        // ---- 멤버(필드·입력 필드·인자·enum 값) 공통 비교 ----
        let common (role: Role) (path: string) (a: MemberDef) (b: MemberDef) =
            if a.Description <> b.Description then
                out.Add(ChangeKind.DescriptionChanged, Severity.Safe, path, $"Description of {((roleName role).ToLowerInvariant())} '{path}' changed")
            match a.IsDeprecated, b.IsDeprecated with
            | false, true -> out.Add(ChangeKind.DeprecationAdded, Severity.Safe, path, $"{(roleName role)} '{path}' was deprecated")
            | true, false -> out.Add(ChangeKind.DeprecationRemoved, Severity.Safe, path, $"{(roleName role)} '{path}' is no longer deprecated")
            | true, true when a.DeprecationReason <> b.DeprecationReason ->
                out.Add(ChangeKind.DeprecationReasonChanged, Severity.Safe, path, $"Deprecation reason of '{path}' changed")
            | _ -> ()
            if a.Directives <> b.Directives then
                out.Add(ChangeKind.DirectiveUsageChanged, Severity.Dangerous, path, $"Directives on '{path}' changed")

        let rec members (role: Role) (parent: string) (oldArr: MemberDef[]) (os: int) (oc: int) (newArr: MemberDef[]) (ns: int) (nc: int) =
            let mutable i = os
            let mutable j = ns
            let oe = os + oc
            let ne = ns + nc
            while i < oe || j < ne do
                let cmp =
                    if i >= oe then 1
                    elif j >= ne then -1
                    else compare oldArr[i].Name newArr[j].Name
                if cmp < 0 then
                    removed role parent oldArr[i]
                    i <- i + 1
                elif cmp > 0 then
                    added role parent newArr[j]
                    j <- j + 1
                else
                    changed role parent oldArr[i] newArr[j]
                    i <- i + 1
                    j <- j + 1

        and removed (role: Role) (parent: string) (m: MemberDef) =
            let path = parent + "." + n m.Name
            let note = if m.IsDeprecated then " (it was deprecated)" else ""
            let kind =
                match role with
                | Field -> ChangeKind.FieldRemoved
                | InputField -> ChangeKind.InputFieldRemoved
                | Argument -> ChangeKind.ArgumentRemoved
                | EnumValue -> ChangeKind.EnumValueRemoved
            out.Add(kind, Severity.Breaking, path, $"{(roleName role)} '{path}' was removed{note}")

        and added (role: Role) (parent: string) (m: MemberDef) =
            let path = parent + "." + n m.Name
            match role with
            | Field -> out.Add(ChangeKind.FieldAdded, Severity.Safe, path, $"Field '{path}: {(fmt m.Type)}' was added")
            | EnumValue ->
                out.Add(ChangeKind.EnumValueAdded, Severity.Dangerous, path, $"Enum value '{path}' was added; clients that switch over all values may not handle it")
            | InputField
            | Argument ->
                let kind = if role = Argument then ChangeKind.ArgumentAdded else ChangeKind.InputFieldAdded
                if m.IsRequired then
                    out.Add(kind, Severity.Breaking, path, $"Required {((roleName role).ToLowerInvariant())} '{path}: {(fmt m.Type)}' was added")
                else
                    out.Add(kind, Severity.Safe, path, $"Optional {((roleName role).ToLowerInvariant())} '{path}: {(fmt m.Type)}' was added")

        and changed (role: Role) (parent: string) (a: MemberDef) (b: MemberDef) =
            let path = parent + "." + n a.Name
            match role with
            | Field ->
                if a.Type.Raw <> b.Type.Raw then
                    let sev = if b.Type.IsSafeOutputChangeFrom a.Type then Severity.Safe else Severity.Breaking
                    out.Add(ChangeKind.FieldTypeChanged, sev, path, $"Field '{path}' changed type from '{(fmt a.Type)}' to '{(fmt b.Type)}'")
                if a.ArgCount > 0 || b.ArgCount > 0 then
                    members Argument path oldDoc.Arguments a.ArgStart a.ArgCount newDoc.Arguments b.ArgStart b.ArgCount
            | InputField
            | Argument ->
                if a.Type.Raw <> b.Type.Raw then
                    let sev = if b.Type.IsSafeInputChangeFrom a.Type then Severity.Safe else Severity.Breaking
                    let kind = if role = Argument then ChangeKind.ArgumentTypeChanged else ChangeKind.InputFieldTypeChanged
                    out.Add(kind, sev, path, $"{(roleName role)} '{path}' changed type from '{(fmt a.Type)}' to '{(fmt b.Type)}'")
                if a.Default <> b.Default then
                    let show id = if id < 0 then "(none)" else n id
                    out.Add(ChangeKind.DefaultValueChanged, Severity.Dangerous, path, $"Default value of '{path}' changed from {(show a.Default)} to {(show b.Default)}")
            | EnumValue -> ()
            common role path a b

        // ---- 참조(인터페이스·유니온 멤버) ----
        let refs (path: string) (isUnion: bool) (a: TypeDef) (b: TypeDef) =
            let o = oldDoc.References
            let nw = newDoc.References
            let mutable i = a.RefStart
            let mutable j = b.RefStart
            let oe = a.RefStart + a.RefCount
            let ne = b.RefStart + b.RefCount
            while i < oe || j < ne do
                let cmp = if i >= oe then 1 elif j >= ne then -1 else compare o[i] nw[j]
                if cmp < 0 then
                    if isUnion then
                        out.Add(ChangeKind.UnionMemberRemoved, Severity.Breaking, path, $"Member '{(n o[i])}' was removed from union '{path}'")
                    else
                        out.Add(ChangeKind.InterfaceRemoved, Severity.Breaking, path, $"'{path}' no longer implements interface '{(n o[i])}'")
                    i <- i + 1
                elif cmp > 0 then
                    if isUnion then
                        out.Add(ChangeKind.UnionMemberAdded, Severity.Dangerous, path, $"Member '{(n nw[j])}' was added to union '{path}'")
                    else
                        out.Add(ChangeKind.InterfaceAdded, Severity.Dangerous, path, $"'{path}' now implements interface '{(n nw[j])}'")
                    j <- j + 1
                else
                    i <- i + 1
                    j <- j + 1

        // ---- 타입 ----
        // 이름 id → 타입 인덱스+1. 0 이면 없음. 해시 없이 배열 한 번 읽기로 찾습니다.
        let index (doc: SchemaDocument) =
            let arr = Array.zeroCreate<int> it.Count
            for ti in 0 .. doc.Types.Length - 1 do
                arr[doc.Types[ti].Name] <- ti + 1
            arr

        let oldIndex = index oldDoc
        let newIndex = index newDoc

        for a in oldDoc.Types do
            let path = n a.Name
            let bi = newIndex[a.Name]
            if bi = 0 then
                out.Add(ChangeKind.TypeRemoved, Severity.Breaking, path, $"Type '{path}' was removed")
            else
                let b = newDoc.Types[bi - 1]
                if a.Kind <> b.Kind then
                    out.Add(ChangeKind.TypeKindChanged, Severity.Breaking, path, $"'{path}' changed from {(kindLabel a.Kind)} to {(kindLabel b.Kind)}")
                else
                    if a.Description <> b.Description then
                        out.Add(ChangeKind.DescriptionChanged, Severity.Safe, path, $"Description of type '{path}' changed")
                    if a.Directives <> b.Directives then
                        out.Add(ChangeKind.DirectiveUsageChanged, Severity.Dangerous, path, $"Directives on type '{path}' changed")
                    let role =
                        match a.Kind with
                        | TypeKind.Object
                        | TypeKind.Interface -> ValueSome Field
                        | TypeKind.InputObject -> ValueSome InputField
                        | TypeKind.Enum -> ValueSome EnumValue
                        | _ -> ValueNone
                    match role with
                    | ValueSome r -> members r path oldDoc.Members a.MemberStart a.MemberCount newDoc.Members b.MemberStart b.MemberCount
                    | ValueNone -> ()
                    match a.Kind with
                    | TypeKind.Object
                    | TypeKind.Interface -> refs path false a b
                    | TypeKind.Union -> refs path true a b
                    | _ -> ()

        for b in newDoc.Types do
            if oldIndex[b.Name] = 0 then
                let path = n b.Name
                out.Add(ChangeKind.TypeAdded, Severity.Safe, path, $"Type '{path}' ({(kindLabel b.Kind)}) was added")

        // ---- 디렉티브 정의 ----
        let directives (doc: SchemaDocument) =
            let d = Dictionary<int, DirectiveDef>()
            for x in doc.Directives do
                d[x.Name] <- x
            d

        let oldDirs = directives oldDoc
        let newDirs = directives newDoc
        for a in oldDoc.Directives do
            let path = "@" + n a.Name
            match newDirs.TryGetValue a.Name with
            | false, _ -> out.Add(ChangeKind.DirectiveRemoved, Severity.Breaking, path, $"Directive '{path}' was removed")
            | true, b ->
                if a.Description <> b.Description then
                    out.Add(ChangeKind.DescriptionChanged, Severity.Safe, path, $"Description of directive '{path}' changed")
                let gone = a.Locations &&& ~~~b.Locations
                let come = b.Locations &&& ~~~a.Locations
                for bit in 0 .. Kw.LocationCount - 1 do
                    if (gone >>> bit) &&& 1u = 1u then
                        out.Add(ChangeKind.DirectiveLocationRemoved, Severity.Breaking, path, $"Location '{(locationName bit)}' was removed from directive '{path}'")
                    if (come >>> bit) &&& 1u = 1u then
                        out.Add(ChangeKind.DirectiveLocationAdded, Severity.Safe, path, $"Location '{(locationName bit)}' was added to directive '{path}'")
                if a.Repeatable && not b.Repeatable then
                    out.Add(ChangeKind.DirectiveRepeatableChanged, Severity.Breaking, path, $"Directive '{path}' is no longer repeatable")
                elif not a.Repeatable && b.Repeatable then
                    out.Add(ChangeKind.DirectiveRepeatableChanged, Severity.Safe, path, $"Directive '{path}' is now repeatable")
                members Argument path oldDoc.Arguments a.ArgStart a.ArgCount newDoc.Arguments b.ArgStart b.ArgCount
        for b in newDoc.Directives do
            if not (oldDirs.ContainsKey b.Name) then
                let path = "@" + n b.Name
                out.Add(ChangeKind.DirectiveAdded, Severity.Safe, path, $"Directive '{path}' was added")

        // ---- 루트 연산 타입 ----
        let root (label: string) (a: int) (b: int) =
            if a <> b then
                let path = "schema." + label
                if a < 0 then
                    out.Add(ChangeKind.RootTypeChanged, Severity.Safe, path, $"Root {label} type '{(n b)}' was added")
                elif b < 0 then
                    out.Add(ChangeKind.RootTypeChanged, Severity.Breaking, path, $"Root {label} type '{(n a)}' was removed")
                else
                    out.Add(ChangeKind.RootTypeChanged, Severity.Breaking, path, $"Root {label} type changed from '{(n a)}' to '{(n b)}'")

        root "query" oldDoc.QueryType newDoc.QueryType
        root "mutation" oldDoc.MutationType newDoc.MutationType
        root "subscription" oldDoc.SubscriptionType newDoc.SubscriptionType

        out.Finish()
