namespace GraphDiff.Core

open System

/// 변경이 기존 사용처에 주는 영향입니다.
type Severity =
    /// 기존 사용처가 그대로 동작합니다.
    | Safe = 0
    /// 기존 사용처는 동작하지만 결과나 동작이 달라질 수 있습니다.
    | Dangerous = 1
    /// 기존 사용처가 깨집니다.
    | Breaking = 2

type ChangeKind =
    // 스키마 ----------------------------------------------------------------
    | TypeAdded = 1
    | TypeRemoved = 2
    | TypeKindChanged = 3
    | FieldAdded = 10
    | FieldRemoved = 11
    | FieldTypeChanged = 12
    | ArgumentAdded = 20
    | ArgumentRemoved = 21
    | ArgumentTypeChanged = 22
    | DefaultValueChanged = 23
    | InputFieldAdded = 30
    | InputFieldRemoved = 31
    | InputFieldTypeChanged = 32
    | EnumValueAdded = 40
    | EnumValueRemoved = 41
    | UnionMemberAdded = 50
    | UnionMemberRemoved = 51
    | InterfaceAdded = 55
    | InterfaceRemoved = 56
    | DirectiveAdded = 60
    | DirectiveRemoved = 61
    | DirectiveLocationAdded = 62
    | DirectiveLocationRemoved = 63
    | DirectiveRepeatableChanged = 64
    | RootTypeChanged = 70
    | DescriptionChanged = 80
    | DeprecationAdded = 81
    | DeprecationRemoved = 82
    | DeprecationReasonChanged = 83
    | DirectiveUsageChanged = 84
    // 쿼리 ------------------------------------------------------------------
    | OperationAdded = 100
    | OperationRemoved = 101
    | OperationKindChanged = 102
    | VariableAdded = 110
    | VariableRemoved = 111
    | VariableTypeChanged = 112
    | SelectionAdded = 120
    | SelectionRemoved = 121
    | SelectionFieldChanged = 122
    | SelectionArgumentsChanged = 123
    | FragmentAdded = 130
    | FragmentRemoved = 131
    | FragmentTypeConditionChanged = 132

/// 변경 하나입니다. Path 는 `Type.field.argument`, `@directive.argument`, `Operation.field.child` 꼴입니다.
type Change =
    { Kind: ChangeKind
      Severity: Severity
      Path: string
      Message: string }

/// diff 결과입니다. Changes 는 Path 순으로 정렬돼 있습니다.
[<Sealed>]
type DiffResult(changes: Change[]) =
    let count (s: Severity) =
        let mutable n = 0
        for c in changes do
            if c.Severity = s then n <- n + 1
        n

    let breaking = count Severity.Breaking
    let dangerous = count Severity.Dangerous
    let safe = count Severity.Safe

    member _.Changes = changes
    member _.BreakingCount = breaking
    member _.DangerousCount = dangerous
    member _.SafeCount = safe
    member _.HasBreakingChanges = breaking > 0
    member _.IsEmpty = changes.Length = 0

    /// 가장 심한 변경의 단계. 변경이 없으면 null.
    member _.MaxSeverity: Nullable<Severity> =
        if breaking > 0 then Nullable Severity.Breaking
        elif dangerous > 0 then Nullable Severity.Dangerous
        elif safe > 0 then Nullable Severity.Safe
        else Nullable()

[<Sealed>]
type internal ChangeSink() =
    let items = ResizeArray<Change>()

    member _.Add(kind: ChangeKind, severity: Severity, path: string, message: string) =
        items.Add
            { Kind = kind
              Severity = severity
              Path = path
              Message = message }

    member _.Finish() =
        // 경로 순, 같은 경로 안에서는 종류 순으로 결정적으로 정렬합니다(sortWith 는 안정 정렬).
        let sorted = items.ToArray() |> Array.sortWith (fun a b ->
            let c = String.CompareOrdinal(a.Path, b.Path)
            if c <> 0 then c else compare (int a.Kind) (int b.Kind))
        DiffResult sorted
