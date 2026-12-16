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

    static member DiffSchemas(oldSource: Source, newSource: Source) : DiffResult =
        let it = Interner()
        let a = SchemaParser.parse it oldSource
        let b = SchemaParser.parse it newSource
        SchemaDiff.diff a b

    static member DiffSchemas(oldSdl: string, newSdl: string) =
        GraphQLDiff.DiffSchemas(Source.OfString(oldSdl, "old"), Source.OfString(newSdl, "new"))

    static member DiffSchemas(oldSdl: ReadOnlySpan<byte>, newSdl: ReadOnlySpan<byte>) =
        GraphQLDiff.DiffSchemas(Source.OfBytes(oldSdl, "old"), Source.OfBytes(newSdl, "new"))

    static member DiffQueries(oldSource: Source, newSource: Source) : DiffResult =
        let it = Interner()
        let a = QueryParser.parse it oldSource
        let b = QueryParser.parse it newSource
        QueryDiff.diff a b

    static member DiffQueries(oldDocument: string, newDocument: string) =
        GraphQLDiff.DiffQueries(Source.OfString(oldDocument, "old"), Source.OfString(newDocument, "new"))

    static member DiffQueries(oldDocument: ReadOnlySpan<byte>, newDocument: ReadOnlySpan<byte>) =
        GraphQLDiff.DiffQueries(Source.OfBytes(oldDocument, "old"), Source.OfBytes(newDocument, "new"))

    /// 이 기기에서 SIMD 렉서를 쓰는지.
    static member IsSimdAccelerated = Lexer.IsSimdAccelerated
