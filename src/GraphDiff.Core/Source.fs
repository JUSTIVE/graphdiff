namespace GraphDiff.Core

open System
open System.IO
open System.Text

/// 문법 오류입니다. 오프셋과 1부터 세는 줄·열을 함께 담습니다.
type GraphQLSyntaxException(message: string, sourceName: string, offset: int, line: int, column: int) =
    inherit Exception($"{sourceName}:{line}:{column}: {message}")
    member _.Reason = message
    member _.SourceName = sourceName
    member _.Offset = offset
    member _.Line = line
    member _.Column = column

/// 파싱할 UTF-8 입력입니다.
///
/// 렉서는 64바이트 블록을 통째로 벡터 레지스터에 올리므로, 끝 경계를 따로 검사하지 않도록
/// 실제 길이 뒤에 공백(0x20) 패딩을 덧대 둡니다. 공백은 어떤 토큰도 이어 붙이지 않으므로
/// 패딩을 읽어도 결과가 바뀌지 않습니다.
[<Sealed>]
type Source private (bytes: byte[], length: int, name: string) =
    static let padding = 128

    static let create (length: int) =
        let buf = Array.zeroCreate<byte> (length + padding)
        Span<byte>(buf, length, padding).Fill(32uy)
        buf

    /// 패딩까지 포함한 버퍼입니다. 앞의 Length 바이트만 입력입니다.
    member _.Bytes = bytes
    member _.Length = length
    member _.Name = name

    static member Padding = padding

    static member OfBytes(data: ReadOnlySpan<byte>, name: string) =
        let buf = create data.Length
        data.CopyTo(Span<byte>(buf))
        Source(buf, data.Length, name)

    static member OfBytes(data: byte[]) = Source.OfBytes(ReadOnlySpan<byte>(data), "<input>")

    static member OfString(text: string, name: string) =
        let n = Encoding.UTF8.GetByteCount text
        let buf = create n
        Encoding.UTF8.GetBytes(text, 0, text.Length, buf, 0) |> ignore
        Source(buf, n, name)

    static member OfString(text: string) = Source.OfString(text, "<input>")

    /// 파일을 패딩 버퍼로 바로 읽습니다. 한 번 더 복사하지 않습니다.
    static member OfFile(path: string) =
        use fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.SequentialScan)
        let len = fs.Length
        if len > int64 (Int32.MaxValue - padding) then
            raise (IOException($"{path}: input larger than 2 GiB is not supported"))
        let n = int len
        let buf = create n
        let mutable read = 0
        while read < n do
            let r = fs.Read(buf, read, n - read)
            if r = 0 then raise (EndOfStreamException path)
            read <- read + r
        Source(buf, n, path)

    static member OfStream(stream: Stream, name: string) =
        use ms = new MemoryStream()
        stream.CopyTo ms
        Source.OfBytes(ReadOnlySpan<byte>(ms.GetBuffer(), 0, int ms.Length), name)

    /// 오프셋을 1부터 세는 (줄, 열)로 바꿉니다. 오류를 낼 때만 부르므로 느려도 됩니다.
    member _.Position(offset: int) : struct (int * int) =
        let off = max 0 (min offset length)
        let span = ReadOnlySpan<byte>(bytes, 0, off)
        let line = MemoryExtensions.Count(span, 10uy) + 1
        let lastNl = MemoryExtensions.LastIndexOf(span, 10uy)
        struct (line, off - lastNl)

    member s.Error(message: string, offset: int) =
        let struct (line, col) = s.Position offset
        GraphQLSyntaxException(message, name, offset, line, col)

    member _.Text(start: int, len: int) = Encoding.UTF8.GetString(bytes, start, len)
