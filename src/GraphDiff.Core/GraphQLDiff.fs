namespace GraphDiff

open System
open GraphDiff.Core

/// 다른 프로그램(C#·F#·CLI)이 붙는 진입점입니다.
///
/// 두 문서를 같은 인터너로 파싱해 diff 합니다. 낮은 수준의 API 가 필요하면
/// GraphDiff.Core 의 Lexer·SchemaParser·QueryParser·SchemaDiff·QueryDiff 를 바로 쓰면 됩니다.
[<AbstractClass; Sealed>]
type GraphQLDiff =
    static member ParseSchema(source: Source, interner: Interner) = SchemaParser.parse interner source
    static member ParseQuery(source: Source, interner: Interner) = QueryParser.parse interner source

    /// 바뀐 정의만 파싱하는 증분 diff 입니다(SchemaIncremental). 결과는 두 문서를 통째로 비교한 것과 같습니다.
    static member DiffSchemas(oldSource: Source, newSource: Source) : DiffResult =
        SchemaIncremental.diff oldSource newSource

    /// 두 문서를 통째로 파싱해 비교합니다. 결과는 DiffSchemas 와 같고, 두 문서에서 바이트가 같은 정의
    /// 본문 안의 문법 오류까지 모두 알립니다(DiffSchemas 는 그런 본문을 건너뜁니다).
    static member DiffSchemasStrict(oldSource: Source, newSource: Source) : DiffResult =
        SchemaIncremental.diffFull oldSource newSource

    static member DiffSchemas(oldSdl: string, newSdl: string) =
        GraphQLDiff.DiffSchemas(Source.OfString(oldSdl, "old"), Source.OfString(newSdl, "new"))

    static member DiffSchemas(oldSdl: ReadOnlySpan<byte>, newSdl: ReadOnlySpan<byte>) =
        GraphQLDiff.DiffSchemas(Source.OfBytes(oldSdl, "old"), Source.OfBytes(newSdl, "new"))

    /// 바뀐 연산·프래그먼트만 파싱하는 증분 diff 입니다(QueryIncremental). 결과는 두 문서를 통째로 비교한 것과 같습니다.
    static member DiffQueries(oldSource: Source, newSource: Source) : DiffResult =
        QueryIncremental.diff oldSource newSource

    /// 두 문서를 통째로 파싱해 비교합니다. 결과는 DiffQueries 와 같고, 모든 문법 오류를 알립니다.
    static member DiffQueriesStrict(oldSource: Source, newSource: Source) : DiffResult =
        QueryIncremental.diffFull oldSource newSource

    static member DiffQueries(oldDocument: string, newDocument: string) =
        GraphQLDiff.DiffQueries(Source.OfString(oldDocument, "old"), Source.OfString(newDocument, "new"))

    static member DiffQueries(oldDocument: ReadOnlySpan<byte>, newDocument: ReadOnlySpan<byte>) =
        GraphQLDiff.DiffQueries(Source.OfBytes(oldDocument, "old"), Source.OfBytes(newDocument, "new"))

    /// 이 기기에서 SIMD 렉서를 쓰는지.
    static member IsSimdAccelerated = Lexer.IsSimdAccelerated
