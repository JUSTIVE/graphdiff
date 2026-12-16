/// 벤치마크 입력입니다.
///   - github: GitHub 공개 GraphQL 스키마(bench/data/github.graphql, scripts/fetch-bench-data.sh 로 받음)
///   - synthetic: Synthetic.schema 로 만든 큰 스키마
///   - queries: Synthetic.queries 로 만든 실행 문서
/// "-new" 가 붙은 이름은 diff 용 변형본입니다.
module GraphDiff.Bench.Data

open System
open System.IO
open System.Text
open System.Text.RegularExpressions

let repoRoot =
    let rec up (dir: DirectoryInfo) =
        if isNull dir then failwith "GraphDiff.slnx not found above the benchmark binary"
        elif File.Exists(Path.Combine(dir.FullName, "GraphDiff.slnx")) then dir.FullName
        else up dir.Parent
    up (DirectoryInfo AppContext.BaseDirectory)

let private github () =
    let path = Path.Combine(repoRoot, "bench", "data", "github.graphql")
    if not (File.Exists path) then
        failwithf "%s is missing. Run scripts/fetch-bench-data.sh first." path
    File.ReadAllText path

/// GitHub 스키마를 문법이 깨지지 않게 바꿉니다: every 번째 필드마다 `!` 를 넣거나 빼고, renameEvery 번째마다 이름을 바꿉니다.
let private mutateGithubEvery (every: int) (renameEvery: int) (text: string) =
    let fieldLine = Regex(@"^(\s+)(\w+)(: [\w\[\]!]+)$", RegexOptions.Compiled)
    let lines = text.Split('\n')
    let mutable k = 0
    for i in 0 .. lines.Length - 1 do
        let line = lines[i]
        let m = fieldLine.Match line
        if m.Success then
            k <- k + 1
            if k % renameEvery = 0 then lines[i] <- m.Groups[1].Value + m.Groups[2].Value + "Renamed" + m.Groups[3].Value
            elif k % every = 0 then lines[i] <- (if line.EndsWith "!" then line.TrimEnd '!' else line + "!")
    String.Join("\n", lines)

let private cache = Collections.Generic.Dictionary<string, byte[]>()

let load (name: string) : byte[] =
    match cache.TryGetValue name with
    | true, b -> b
    | _ ->
        let text =
            match name with
            | "github" -> github ()
            | "github-new" -> mutateGithubEvery 50 200 (github ())
            // 실제 PR 에 가까운 작은 변경: 필드 약 10개 nullability 변경, 2개 이름 변경
            | "github-few" -> github ()
            | "github-few-new" -> mutateGithubEvery 1000 5000 (github ())
            | "synthetic" -> Synthetic.schema 5000 42 false
            | "synthetic-new" -> Synthetic.schema 5000 42 true
            | "queries" -> Synthetic.queries 3000 7 false
            | "queries-new" -> Synthetic.queries 3000 7 true
            // 실제 PR 에 가까운 작은 변경: 선택 2만 개 중 한 곳꼴
            | "queries-few" -> Synthetic.queries 3000 7 false
            | "queries-few-new" -> Synthetic.queriesWithRate 3000 7 20000
            | _ -> failwithf "unknown input '%s'" name
        let b = Encoding.UTF8.GetBytes text
        cache[name] <- b
        b
