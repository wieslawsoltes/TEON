# Token-Efficient Object Notation (TEON) Specification

## 1. Overview
- **Purpose:** TEON retains JSON’s data model (objects, arrays, strings, numbers, booleans, null) while significantly reducing character/token count for AI-oriented workloads.
- **Scope:** Human-readable yet compact notation for inter-agent messaging, storage, and transport across any language/runtime. Key ordering is optional; implementations may preserve it but do not rely on it.
- **Philosophy:** Eliminate redundant JSON syntax through indentation, single-pass parsing, and schema-aware tables while remaining streaming friendly and SIMD-amenable.

## 2. Design Goals
1. **Token efficiency:** Typical savings of 30–60 % versus JSON by removing braces, most commas, and repeated quotes.
2. **Full JSON compatibility:** Every JSON structure has a TEON equivalent and vice versa.
3. **Streaming + SIMD:** Format relies on predictable delimiters (`:`, `,`, newline, indentation) enabling single-pass streaming parsers and vectorized scans of structural characters.
4. **Human accessible:** Text-form with indentation makes debugging feasible, unlike binary or base64 encodings.
5. **Language agnostic:** Works wherever JSON does; no schema pre-registration required.

## 3. Core Syntax
### 3.1 Whitespace & Layout
- Documents are line oriented; indentation (spaces, consistent per document) signals nesting, similar to YAML.
- Lines ending with `:` and no inline value denote keys whose value will be defined in the indented block that follows.
- Blank lines are allowed between completed values. Tabs are discouraged to avoid ambiguity.
- Lines starting with `#` are treated as comments (ignored by the reference parser).

### 3.2 Objects
- Each object member is `key: value`.
- Keys are unquoted unless they contain special characters or leading/trailing whitespace.
- Scalars (number, boolean, null, bare string) remain on the same line as the key:  
  ```
  title: Hello World
  active: true
  score: 45.7
  ```
- Nested objects/arrays omit the inline value and continue in the indented block:
  ```
  user:
    id: 123
    profile:
      name: Ada
      skills: null
  ```

### 3.3 Arrays
TEON offers two encodings:
1. **Tabular arrays (uniform objects):**  
   `name[length]{field1,field2,...}:` introduces the array. Each indented row is a CSV-style line whose columns map to the declared fields.  
   ```
   users[3]{id,name,role,salary}:
     1,Alice,admin,75000
     2,Bob,user,65000
     3,Charlie,user,70000
   ```
   - The bracketed length is optional when unknown but should be set when available for parser predictability.
   - Schema headers eliminate repeated keys, yielding large token savings.

2. **Primitive or heterogeneous arrays:**  
   - Inline list: `tags[3]: admin,ops,dev`
   - Multiline list items: each indented line (optionally prefixed with `-`) holds a value.

### 3.4 Strings and Scalars
- Unquoted strings may not contain commas (array delimiter), `:` (key/value separator), or leading/trailing spaces. Use double quotes when such characters are needed.
- Quoted strings reuse JSON escape sequences (`\"`, `\\`, `\n`, `\t`, `\r`).
- Numbers follow JSON numeric syntax (integers or floats with optional exponent). `true`, `false`, `null` retain their literal tokens.

## 4. Formal Grammar (abbreviated EBNF)
```
document    ::= element+
element     ::= INDENT? key ":" valuePart
valuePart   ::= scalar
              | newline INDENT object
              | newline INDENT array
object      ::= element+
array       ::= arrayHeader ":" (valueList | newline INDENT listItems)
arrayHeader ::= key ("[" length? "]")? schema?
schema      ::= "{" KEY ("," KEY)* "}"
length      ::= DIGITS
valueList   ::= value ("," value)*
listItems   ::= "-"? value (newline INDENT "-"? value)*
value       ::= string | number | "true" | "false" | "null" | object | array
string      ::= QUOTED_STRING | UNQUOTED_STRING
```
Notes:
- `INDENT` represents consistent leading spaces.
- `KEY` matches JSON object keys excluding `:` and delimiters unless quoted.
- `UNQUOTED_STRING` strips outer whitespace; quote strings that must preserve it.

## 5. Worked Examples
| JSON | TEON | Notes |
| --- | --- | --- |
| `{ "id": 101, "name": "Alice", "active": true, "score": 45.7, "nickname": null }` | `id: 101`<br>`name: Alice`<br>`active: true`<br>`score: 45.7`<br>`nickname: null` | ~30 % fewer tokens; no braces/commas. |
| `{ "user": { "id": 123, "profile": { "name": "Ada", "skills": null }}}` | `user:`<br>&nbsp;&nbsp;`id: 123`<br>&nbsp;&nbsp;`profile:`<br>&nbsp;&nbsp;&nbsp;&nbsp;`name: Ada`<br>&nbsp;&nbsp;&nbsp;&nbsp;`skills: null` | Indentation replaces nested braces. |
| Uniform user array (3 objects) | `users[3]{id,name,role,salary}:`<br>&nbsp;&nbsp;`1,Alice,admin,75000`<br>&nbsp;&nbsp;`2,Bob,user,65000`<br>&nbsp;&nbsp;`3,Charlie,user,70000` | Keys listed once in schema header. |
| `{"tags": ["admin", "ops", "dev"]}` | `tags[3]: admin,ops,dev` | Inline primitive array, comma-separated. |
| `{"note": "Hello, world!", "warning": " padded text "}` | `note: "Hello, world!"`<br>`warning: "  padded text  "` | Quotes required for commas or leading/trailing spaces. |

## 6. Reference Parser (C#) Highlights
- **Single-pass streaming:** Reads from `TextReader`, peeks next non-empty line, and uses indentation comparisons to determine when containers start/end.
- **Context stack:** Maintains active `JsonObject` / `JsonArray` instances, enabling depth-first construction without extra allocations.
- **Scalar parsing:** Detects quoted strings, literals, integers, and floats via invariant culture parsing; falls back to strings when necessary.
- **Tabular arrays:** Recognizes headers like `users[3]{...}`; enforces row counts and schema cardinality for reliability.
- **SIMD readiness:** Because structural characters are few and predictable, implementations can vectorize delimiter discovery similar to `simdjson`.
- **Streaming serialization:** Writers may emit keys and rows as data arrives (array lengths can be written up front or patched afterward).

_Pseudocode excerpt from the chat transcript illustrated stack-based parsing, indentation tracking, CSV splitting for schema rows, and simple escape handling._

## 7. Performance & Use Cases
- **Token and size reduction:** 30–60 % fewer tokens/characters compared to JSON on repetitive data, directly lowering LLM prompt/response costs.
- **Faster parsing:** Fewer structural characters reduce branching; parsers can scan for `:` and `,` using SIMD instructions for high throughput.
- **Streaming-friendly:** Supports processing massive documents without loading them entirely—ideal for logs, telemetry, and database exports.
- **Human-debbugable:** Plain text indentation keeps troubleshooting approachable, unlike binary formats.
- **AI inter-agent communication:** Cuts bandwidth and latency between agents or microservices exchanging structured payloads.

## 8. Sources
- Thakur, A. _“TOON vs JSON: The New Format Designed for AI”_, Dev.to (2025).
- TOON format draft spec v2.0 (GitHub, 2025).
- Kara, E. _“Reduce LLM Token Costs by almost 60% with TOON Format in C#”_, Medium (Nov 2025).
- Arora, A. _“TOON — The Smarter, Lighter JSON for LLMs”_, Dev.to (2025).
- GitHub community implementations of TEON/TOON.

_All sections above are distilled directly from `docs/chat.txt` in this repository._
