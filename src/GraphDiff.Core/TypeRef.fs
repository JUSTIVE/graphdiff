namespace GraphDiff.Core

open System.Text

/// 타입 참조(`[[String!]]!` 같은 것)를 uint64 하나에 담습니다.
///
/// ```
/// 63        52 51                 36 35    32 31                          0
/// +-----------+---------------------+--------+-----------------------------+
/// |  (unused) | non-null bits (16)  | depth  |     named type id (32)      |
/// +-----------+---------------------+--------+-----------------------------+
/// ```
///
/// depth 는 리스트로 감싼 횟수(0..15)이고, non-null 비트 i 는 바깥에서 i 번째 층이 `!` 인지입니다.
/// 층 0 이 가장 바깥, 층 depth 가 이름 붙은 타입입니다.
///
/// 이렇게 담으면 스키마 호환성 규칙이 비트 연산 한 줄이 됩니다.
///   - 출력 위치(필드 타입): 모양이 같고 non-null 을 빼지만 않으면 안전 → `old &&& ~~~new = 0`
///   - 입력 위치(인자·입력 필드): 모양이 같고 non-null 을 더하지만 않으면 안전 → `new &&& ~~~old = 0`
[<Struct; CustomEquality; NoComparison>]
type TypeRef =
    val Raw: uint64
    new(raw: uint64) = { Raw = raw }

    static member MaxListDepth = 15
    static member Create(nameId: int, depth: int, nonNullBits: int) =
        TypeRef(uint64 (uint32 nameId) ||| (uint64 depth <<< 32) ||| (uint64 (uint16 nonNullBits) <<< 36))

    member t.NameId = int (uint32 t.Raw)
    member t.Depth = int ((t.Raw >>> 32) &&& 0xFUL)
    member t.NonNullBits = int ((t.Raw >>> 36) &&& 0xFFFFUL)
    member t.IsNonNullAt(level: int) = (t.NonNullBits >>> level) &&& 1 = 1
    /// 바깥 층이 `!` 이면 인자·입력 필드에서 값을 꼭 줘야 합니다.
    member t.IsNonNull = t.IsNonNullAt 0
    /// 이름과 리스트 깊이가 같은지(`!` 만 다를 수 있음).
    member t.SameShape(o: TypeRef) = (t.Raw &&& 0xFFFFFFFFFUL) = (o.Raw &&& 0xFFFFFFFFFUL)

    /// 출력 위치에서 old → this 가 클라이언트를 깨뜨리지 않는지.
    member t.IsSafeOutputChangeFrom(old: TypeRef) = t.SameShape old && (old.NonNullBits &&& ~~~t.NonNullBits) = 0
    /// 입력 위치에서 old → this 가 호출자를 깨뜨리지 않는지.
    member t.IsSafeInputChangeFrom(old: TypeRef) = t.SameShape old && (t.NonNullBits &&& ~~~old.NonNullBits) = 0

    member t.Format(interner: Interner) =
        let sb = StringBuilder()
        let d = t.Depth
        for _ in 1..d do
            sb.Append '[' |> ignore
        sb.Append(interner.GetString t.NameId) |> ignore
        if t.IsNonNullAt d then sb.Append '!' |> ignore
        for level in d - 1 .. -1 .. 0 do
            sb.Append ']' |> ignore
            if t.IsNonNullAt level then sb.Append '!' |> ignore
        sb.ToString()

    override t.Equals(o: obj) =
        match o with
        | :? TypeRef as r -> r.Raw = t.Raw
        | _ -> false

    override t.GetHashCode() = t.Raw.GetHashCode()

    interface System.IEquatable<TypeRef> with
        member t.Equals(o: TypeRef) = o.Raw = t.Raw

type TypeKind =
    | Scalar = 0
    | Object = 1
    | Interface = 2
    | Union = 3
    | Enum = 4
    | InputObject = 5
