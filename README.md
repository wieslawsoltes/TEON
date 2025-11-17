# TEON

Token‑Efficient Object Notation (TEON) is a human‑readable yet extremely compact alternative to JSON designed for LLM/agent payloads, telemetry streams, and any workload where every token counts. This repository contains the reference C# parser, writer, JSON bridges, benchmarks, and documentation.

## Why TEON?
- **Fewer tokens, same data model:** 30–60 % character reduction versus JSON while preserving JSON’s objects, arrays, scalars, and order semantics when needed.
- **Streaming + SIMD friendly:** Line‑oriented grammar, predictable delimiters, and vectorized scanning keep parsing branch‑light and cache aware.
- **Schema-aware arrays:** Tabular blocks declare a header once so uniform objects can be transmitted row by row without repeating field names.
- **Low allocation APIs:** Parse into a DOM (`TeonNode`), stream into custom visitors, or emit JSON directly through `Utf8JsonWriter` without intermediate allocations.
- **Full ecosystem support:** Ships with writer, options, sample console app, BenchmarkDotNet suite, and a full specification (`specification.md`).

## Installation

```bash
dotnet add package Teon
```

The library targets .NET 10.0. Consumers on earlier runtimes can reference the project directly or copy the generated source files, as the implementation relies only on BCL features available since .NET 6.

## TEON at a Glance

```text
!teon v=1 indent=2 delim=,
title: Hello World
count: 42
active: true
nickname: null
user:
  id: 123
  profile:
    name: Ada
    skills: null
users[3]{id,name,role,salary}:
  1,Alice,admin,75000
  2,Bob,user,65000
  3,Charlie,user,70000
tags[3]: admin,ops,dev
note: "Hello, world!"
warning: "  padded text  "
```

Key syntax elements:
- Indentation replaces `{}` and most commas; directives (`!teon`) configure indent and default delimiters per document.
- Keys are unquoted unless special characters or leading/trailing spaces must be preserved (then fall back to JSON-style quoting).
- Arrays come in two flavors:
  - **Uniform/tabular:** `name[len]{col1,col2,...}` header followed by CSV rows—perfect for repeating objects.
  - **Generic:** Inline (`tags[3]: a,b,c`) or block form where each indented line represents an element (optionally prefixed with `-`).
- Lines starting with `#` are comments (enabled by default). Strings reuse JSON escape sequences.

See `specification.md` for the full grammar, examples, and design rationale.

## Quick Start

```csharp
using System.Text.Json;
using Teon;

const string teon = """
!teon v=1 indent=2 delim=,
title: Hello World
count: 42
users[2]{id,name}:
  1,Ada
  2,Lin
""";

// Parse into TEON DOM
TeonNode root = TeonReader.Parse(teon);

// Bridge to System.Text.Json for downstream components
JsonNode json = TeonJson.ToJsonNode(root);
Console.WriteLine(json.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));

// Write TEON back out
using var stream = File.Create("output.teon");
await TeonWriter.WriteAsync(root, stream);
```

### Streaming visitors

Need to process large payloads without materializing the DOM? Use `ParseAsync` plus `ITeonVisitor`:

```csharp
sealed class CountingVisitor : ITeonVisitor
{
    public int Rows;
    public void OnObjectStart(string? key) { }
    public void OnObjectProperty(string key, TeonNode value) { }
    public void OnObjectEnd() { }
    public void OnArrayStart(string? key, int? length, string[]? schema) { }
    public void OnArrayItem(TeonNode value) => Rows++;
    public void OnArrayEnd() { }
    public void OnScalar(string? key, TeonNode scalar) { }
}

await using var stream = File.OpenRead("data.teon");
var visitor = new CountingVisitor();
await TeonReader.ParseAsync(stream, visitor);
Console.WriteLine($"Parsed {visitor.Rows} rows.");
```

### Direct JSON emission

When you only need JSON output, skip the DOM entirely:

```csharp
using var buffer = new ArrayBufferWriter<byte>();
using var writer = new Utf8JsonWriter(buffer);
var doc = TeonJsonLowAlloc.ParseToJsonDocument(teon, writer, buffer);
```

`TeonJsonLowAlloc` streams TEON straight into `Utf8JsonWriter`, returning a `JsonDocument` view over the produced buffer.

## API Overview

- `TeonReader.Parse(...)` / `ParseAsync(...)`: Load TEON from string, `Stream`, or `TextReader`. Async overloads support cancellation and streaming through visitors.
- `ITeonVisitor`: Callback interface for zero-allocation processing (ingest into your own data structures, send rows to databases, etc.).
- `TeonJson` & `TeonJsonLowAlloc`: Convert TEON nodes to/from `JsonNode`, `JsonDocument`, or write directly to `Utf8JsonWriter`.
- `TeonWriter`: Serialize any `TeonNode` (objects, arrays, scalars) back into TEON with automatic formatting, inline arrays, and schema-aware row emission.
- `TeonAst` (TeonObject/Array/String/...): Lightweight DOM with insertion-order preservation for predictable output.

## Configuration (TeonOptions)

`TeonOptions` lets you align parser/writer behavior with your pipelines:

| Option | Default | Description |
| --- | --- | --- |
| `IndentSize` | 2 | Required indent delta (spaces). Documents using directives can override. |
| `AllowComments` | `true` | Enables `#` line comments. |
| `DefaultDelimiter` | `,` | Fallback delimiter for inline arrays and CSV rows. |
| `AllowDirectives` | `true` | Enables `!teon` header parsing. |
| `DisallowTabIndent` | `true` | Rejects tab-indented documents to prevent ambiguity. |
| `MaxDepth` | 256 | Guards against malicious nesting. |
| `MaxColumns` / `MaxRowChars` | 2048 / 1,000,000 | Hard limits for schema rows. |
| `UseSimd` | `true` | Turns on SIMD-accelerated scanning when hardware permits. |
| `ParallelRowParsing` | `true` | Splits uniform-row parsing across cores (`MaxDegreeOfParallelism`, `ParallelBatchSize`). |
| `Culture` | Invariant | Controls numeric parsing/printing culture. |
| `JsonEscapes` | `true` | Honors JSON escape sequences in quoted strings. |

Pass the same options into `TeonReader`, `TeonWriter`, or `TeonJsonLowAlloc` to ensure consistent behavior across pipelines.

## Samples, Benchmarks, and Docs

- `src/TeonConsoleSample`: Minimal console demo that parses TEON, converts to JSON, and round-trips back. Run with `dotnet run --project src/TeonConsoleSample`.
- `src/Teon.Benchmarks`: BenchmarkDotNet harness comparing TEON parsing/writing against JSON (`dotnet run -c Release --project src/Teon.Benchmarks`).
- `docs/`: Research notes and optimization logs.
- `specification.md`: Authoritative TEON specification referenced by the NuGet package.

## Roadmap & Contributions

Issues and PRs are welcome for:
- Additional language bindings or code generators.
- SIMD/parallel parsing improvements on new runtimes.
- Tooling (VS Code syntax highlighting, schema validators, etc.).

Please follow standard GitHub workflows—fork, branch, add tests where relevant, and target the `main` branch.

## License

Distributed under the MIT License. See `LICENSE` for details.
