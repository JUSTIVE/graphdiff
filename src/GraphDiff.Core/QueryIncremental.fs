namespace GraphDiff.Core

/// 바뀐 정의만 파싱하는 쿼리 diff 입니다(Incremental 엔진). 결과는 QueryDiff.diff 로 두 문서를
/// 통째로 비교한 것과 같습니다. 정의 묶음은 이름 있는 연산, 프래그먼트 단위이고 익명 연산은 항상 파싱합니다.
module QueryIncremental =
    let private plan: Incremental.Plan<QueryDocument> =
        { Skim = Skim.query
          Parse = fun it src tokens ranges _ -> QueryParser.parseCore it src tokens (ValueSome ranges)
          Remap = QueryParser.remap
          Diff = QueryDiff.diff }

    /// 병렬화 기준을 정해 diff 합니다. 테스트가 작은 입력으로 모든 경로(조각 나누기, 동시 파싱)를 타게 할 때 씁니다.
    let internal diffWith (chunkSize: int) (parallelThreshold: int) (parallelParseTokens: int) (headers: bool) (alignMaxChanged: float) (oldSrc: Source) (newSrc: Source) =
        Incremental.run plan chunkSize parallelThreshold parallelParseTokens headers alignMaxChanged oldSrc newSrc

    let diff (oldSrc: Source) (newSrc: Source) : DiffResult =
        Incremental.run plan Incremental.ChunkSize Incremental.ParallelThreshold Incremental.ParallelParseTokens true Incremental.AlignMaxChanged oldSrc newSrc

    /// 두 문서를 통째로 파싱해 비교합니다(비교·검증용).
    let diffFull (oldSrc: Source) (newSrc: Source) : DiffResult =
        let it = Interner()
        let a = QueryParser.parse it oldSrc
        let b = QueryParser.parse it newSrc
        QueryDiff.diff a b
