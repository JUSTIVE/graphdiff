namespace GraphDiff.Core

/// 바뀐 정의만 파싱하는 스키마 diff 입니다(Incremental 엔진). 결과는 SchemaDiff.diff 로 두 문서를
/// 통째로 비교한 것과 같습니다. 정의 묶음은 타입과 그 extend, 디렉티브 단위이고 schema 정의는 항상 파싱합니다.
module SchemaIncremental =
    let private queryKey = Skim.typeKeyOf "Query"
    let private mutationKey = Skim.typeKeyOf "Mutation"
    let private subscriptionKey = Skim.typeKeyOf "Subscription"

    let private plan: Incremental.Plan<SchemaDocument> =
        { Skim = Skim.schema
          Parse =
            fun it src tokens ranges map ->
                // 루트 타입 기본값은 건너뛴 정의까지 포함한 문서 전체 기준이어야 하므로 키 테이블에서 봅니다.
                let roots = struct (map.Find queryKey >= 0, map.Find mutationKey >= 0, map.Find subscriptionKey >= 0)
                SchemaParser.parseCore it src tokens (ValueSome ranges) (ValueSome roots)
          Remap = SchemaParser.remap
          Diff = SchemaDiff.diff }

    /// 병렬화 기준을 정해 diff 합니다. 테스트가 작은 입력으로 모든 경로(조각 나누기, 동시 파싱)를 타게 할 때 씁니다.
    let internal diffWith (chunkSize: int) (parallelThreshold: int) (parallelParseTokens: int) (headers: bool) (alignMaxChanged: float) (oldSrc: Source) (newSrc: Source) =
        Incremental.run plan chunkSize parallelThreshold parallelParseTokens headers alignMaxChanged oldSrc newSrc

    let diff (oldSrc: Source) (newSrc: Source) : DiffResult =
        Incremental.run plan Incremental.ChunkSize Incremental.ParallelThreshold Incremental.ParallelParseTokens true Incremental.AlignMaxChanged oldSrc newSrc

    /// 두 문서를 통째로 파싱해 비교합니다(비교·검증용).
    let diffFull (oldSrc: Source) (newSrc: Source) : DiffResult =
        let it = Interner()
        let a = SchemaParser.parse it oldSrc
        let b = SchemaParser.parse it newSrc
        SchemaDiff.diff a b
