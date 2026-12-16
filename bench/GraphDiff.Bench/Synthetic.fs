/// 결정적인 합성 GraphQL 문서 생성기입니다(같은 seed 면 같은 바이트).
module GraphDiff.Bench.Synthetic

open System
open System.Text

let private scalars = [| "String"; "Int"; "Float"; "Boolean"; "ID" |]

let private wrap (rng: Random) (name: string) =
    match rng.Next 6 with
    | 0 -> name + "!"
    | 1 -> "[" + name + "]"
    | 2 -> "[" + name + "!]!"
    | _ -> name

/// 타입 typeCount 개짜리 스키마. mutate 가 참이면 같은 seed 로 만든 뒤 일부를 바꿉니다.
let schema (typeCount: int) (seed: int) (mutate: bool) =
    let rng = Random seed
    let mrng = Random(seed + 1)
    let change () = mutate && mrng.Next 40 = 0
    let sb = StringBuilder(typeCount * 900)
    let typeName i = sprintf "Type%d" i
    sb.Append("type Query {\n") |> ignore
    for i in 0 .. min 200 (typeCount - 1) do
        sb.AppendFormat("  type{0}(id: ID!, first: Int = 10, after: String): {1}\n", i, typeName i) |> ignore
    sb.Append("}\n\n") |> ignore
    for i in 0 .. typeCount - 1 do
        match i % 10 with
        | 7 ->
            sb.AppendFormat("\"\"\"\n  Enum number {0}.\n  Used for benchmarks.\n\"\"\"\nenum {1} {{\n", i, typeName i) |> ignore
            for v in 0 .. 5 + rng.Next 10 do
                if not (change ()) then sb.AppendFormat("  VALUE_{0}\n", v) |> ignore
            sb.Append("}\n\n") |> ignore
        | 8 ->
            sb.AppendFormat("input {0} {{\n", typeName i) |> ignore
            for f in 0 .. 3 + rng.Next 8 do
                let t = wrap rng scalars[rng.Next scalars.Length]
                let t = if change () then t.TrimEnd('!') + "!" else t
                sb.AppendFormat("  field{0}: {1}\n", f, t) |> ignore
            sb.Append("}\n\n") |> ignore
        | 9 when i > 2 ->
            sb.AppendFormat("union {0} = {1} | {2}", typeName i, typeName (i - 1 - (i - 1) % 10), typeName (i - 2 - (i - 2) % 10 + 1)) |> ignore
            if change () then sb.AppendFormat(" | {0}", typeName (i - 3 - (i - 3) % 10 + 2)) |> ignore
            sb.Append("\n\n") |> ignore
        | _ ->
            sb.AppendFormat("\"\"\"\nObject type number {0}. It has a few fields and\nsome arguments so that the parser has work to do.\n\"\"\"\ntype {1} {{\n", i, typeName i)
            |> ignore
            for f in 0 .. 4 + rng.Next 12 do
                // 변형 여부와 상관없이 rng 를 같은 순서로 뽑아야 변형본이 원본과 어긋나지 않습니다.
                let target =
                    if rng.Next 3 = 0 && i > 0 then
                        let k = rng.Next i
                        typeName (k - k % 10)
                    else
                        scalars[rng.Next scalars.Length]
                let t = wrap rng target
                let hasArgs = rng.Next 3 = 0
                let deprecated = rng.Next 15 = 0
                if not (change ()) then
                    sb.AppendFormat("  \"Field {0} of {1}\"\n  field{0}", f, typeName i) |> ignore
                    if hasArgs then
                        sb.Append("(first: Int = 10, filter: String, orderBy: [String!])") |> ignore
                    let t = if change () then t + (if t.EndsWith "!" then "" else "!") else t
                    sb.AppendFormat(": {0}", t) |> ignore
                    if deprecated || change () then sb.Append(" @deprecated(reason: \"use something else\")") |> ignore
                    sb.Append('\n') |> ignore
            if change () then sb.Append("  addedField: String\n") |> ignore
            sb.Append("}\n\n") |> ignore
    sb.ToString()

/// 연산 opCount 개짜리 실행 문서.
/// 연산 opCount 개짜리 실행 문서. rate 는 변형 확률의 역수입니다(30 이면 선택마다 1/30). 0 이면 변형하지 않습니다.
let queriesWithRate (opCount: int) (seed: int) (rate: int) =
    let rng = Random seed
    let mrng = Random(seed + 1)
    let change () = rate > 0 && mrng.Next rate = 0
    let sb = StringBuilder(opCount * 600)
    let rec selection (out: StringBuilder) (depth: int) (indent: string) =
        out.Append(indent).Append("id\n") |> ignore
        let n = 2 + rng.Next 6
        for k in 0..n do
            let alias = rng.Next 6 = 0
            let args = rng.Next 4 = 0
            let nested = depth < 4 && rng.Next 3 = 0
            // 지운 선택도 자식까지 버림 버퍼에 써서 rng 순서를 원본과 맞춥니다.
            let w = if change () then StringBuilder() else out
            w.Append(indent) |> ignore
            if alias then w.AppendFormat("alias{0}: ", k) |> ignore
            w.AppendFormat("field{0}", k) |> ignore
            if args then w.AppendFormat("(first: {0}, after: $cursor)", (if change () then 20 else 10)) |> ignore
            if nested then
                w.Append(" {\n") |> ignore
                selection w (depth + 1) (indent + "  ")
                w.Append(indent).Append("}\n") |> ignore
            else
                w.Append('\n') |> ignore
        if rng.Next 5 = 0 then out.Append(indent).Append("...CommonFields\n") |> ignore
    for i in 0 .. opCount - 1 do
        sb.AppendFormat("query Operation{0}($id: ID!, $cursor: String{1}) {{\n", i, (if change () then ", $extra: Int!" else "")) |> ignore
        selection sb 0 "  "
        sb.Append("}\n\n") |> ignore
    sb.Append("fragment CommonFields on Node {\n  id\n  createdAt\n}\n") |> ignore
    sb.ToString()

let queries (opCount: int) (seed: int) (mutate: bool) = queriesWithRate opCount seed (if mutate then 30 else 0)
