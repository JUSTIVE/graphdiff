module GraphDiff.Cli.Output

open System
open System.IO
open System.Text.Encodings.Web
open System.Text.Json
open GraphDiff.Core

type Format =
    | Text
    | Json
    | Markdown

let private severityName (s: Severity) =
    match s with
    | Severity.Breaking -> "breaking"
    | Severity.Dangerous -> "dangerous"
    | _ -> "safe"

let writeJson (stream: Stream) (result: DiffResult) =
    use w = new Utf8JsonWriter(stream, JsonWriterOptions(Indented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping))
    w.WriteStartObject()
    w.WriteStartObject "summary"
    w.WriteNumber("breaking", result.BreakingCount)
    w.WriteNumber("dangerous", result.DangerousCount)
    w.WriteNumber("safe", result.SafeCount)
    w.WriteEndObject()
    w.WriteStartArray "changes"
    for c in result.Changes do
        w.WriteStartObject()
        w.WriteString("severity", severityName c.Severity)
        w.WriteString("kind", c.Kind.ToString())
        w.WriteString("path", c.Path)
        w.WriteString("message", c.Message)
        w.WriteEndObject()
    w.WriteEndArray()
    w.WriteEndObject()
    w.Flush()
    stream.WriteByte 10uy

let private groups =
    [ Severity.Breaking, "Breaking changes", "✖", "\u001b[31m"
      Severity.Dangerous, "Dangerous changes", "⚠", "\u001b[33m"
      Severity.Safe, "Safe changes", "✔", "\u001b[32m" ]

let writeText (out: TextWriter) (color: bool) (result: DiffResult) =
    let paint (code: string) (s: string) = if color then code + s + "\u001b[0m" else s
    if result.IsEmpty then
        out.WriteLine "No changes."
    else
        for sev, title, mark, code in groups do
            let items = result.Changes |> Array.filter (fun c -> c.Severity = sev)
            if items.Length > 0 then
                out.WriteLine(paint "\u001b[1m" ($"{title} ({items.Length})"))
                for c in items do
                    out.WriteLine($"  {(paint code mark)} {c.Message}")
                out.WriteLine()
        out.WriteLine(
            (paint "\u001b[31m" (string result.BreakingCount)) + " breaking, "
            + (paint "\u001b[33m" (string result.DangerousCount)) + " dangerous, "
            + (paint "\u001b[32m" (string result.SafeCount)) + " safe"
        )

let writeMarkdown (out: TextWriter) (result: DiffResult) =
    if result.IsEmpty then
        out.WriteLine "No changes."
    else
        out.WriteLine($"**{result.BreakingCount} breaking**, {result.DangerousCount} dangerous, {result.SafeCount} safe")
        out.WriteLine()
        out.WriteLine "| | Path | Change |"
        out.WriteLine "|---|---|---|"
        for c in result.Changes do
            let mark =
                match c.Severity with
                | Severity.Breaking -> "✖"
                | Severity.Dangerous -> "⚠"
                | _ -> "✔"
            let message = c.Message.Replace("|", "\\|")
            out.WriteLine($"| {mark} | `{c.Path}` | {message} |")
