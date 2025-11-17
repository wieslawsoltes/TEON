// TeonJsonLowAlloc.cs
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

namespace Teon
{
    /// <summary>
    /// Streaming TEON parser that writes directly into <see cref="Utf8JsonWriter"/> and materializes a <see cref="JsonDocument"/>
    /// without allocating the intermediate <see cref="TeonNode"/> DOM.
    /// </summary>
    public static class TeonJsonLowAlloc
    {
        public static JsonDocument ParseToJsonDocument(string teon, TeonOptions? options = null, ArrayBufferWriter<byte>? reusableBuffer = null)
        {
            options ??= TeonOptions.Default;
            var buffer = reusableBuffer ?? new ArrayBufferWriter<byte>(4096);
            using var writer = new Utf8JsonWriter(buffer);
            return ParseToJsonDocument(teon, writer, buffer, options);
        }

        public static JsonDocument ParseToJsonDocument(
            string teon,
            Utf8JsonWriter writer,
            ArrayBufferWriter<byte> buffer,
            TeonOptions? options = null)
        {
            options ??= TeonOptions.Default;
            buffer.Clear();
            writer.Reset(buffer);

            var parser = new StreamingParser(teon.AsSpan(), options, writer);
            parser.Parse();
            writer.Flush();
            return JsonDocument.Parse(buffer.WrittenMemory);
        }

        public static JsonDocument ParseToJsonDocument(Stream utf8Stream, TeonOptions? options = null, ArrayBufferWriter<byte>? reusableBuffer = null)
        {
            using var reader = new StreamReader(
                utf8Stream,
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                detectEncodingFromByteOrderMarks: true,
                bufferSize: 1 << 16,
                leaveOpen: true);
            string text = reader.ReadToEnd();
            return ParseToJsonDocument(text, options, reusableBuffer);
        }

        private ref struct StreamingParser
        {
            private readonly ReadOnlySpan<char> _text;
            private readonly Utf8JsonWriter _writer;
            private readonly TeonOptions _options;
            private readonly int _indentSize;
            private readonly int _length;
            private int _index;
            private readonly Stack<Frame> _stack;
            [ThreadStatic] private static Stack<Frame>? s_frameCache;

            private struct Frame
            {
                public Frame(int indent, Container kind)
                {
                    Indent = indent;
                    Kind = kind;
                }

                public int Indent { get; }
                public Container Kind { get; }
            }

            private enum Container : byte
            {
                Object,
                Array
            }

            private struct ColumnInfo
            {
                public int Start;
                public int Length;
                public bool NeedsUnescape;
            }

            public StreamingParser(ReadOnlySpan<char> source, TeonOptions options, Utf8JsonWriter writer)
            {
                _text = source;
                _writer = writer;
                _options = options;
                _indentSize = options.IndentSize <= 0 ? 2 : options.IndentSize;
                _length = source.Length;
                _index = 0;
                _stack = s_frameCache ??= new Stack<Frame>(8);
                _stack.Clear();
            }

            public void Parse()
            {
                if (_options.AllowDirectives && TryPeekNonEmptyLine(out _, out var li, out var le, out var indent))
                {
                    var directive = _text.Slice(li + indent, le - (li + indent));
                    if (directive.StartsWith("!teon".AsSpan(), StringComparison.Ordinal))
                        AdvanceLine();
                }

                _writer.WriteStartObject();
                _stack.Push(new Frame(0, Container.Object));

                while (TryPeekNonEmptyLine(out _, out var lineStart, out var lineEnd, out var lineIndent))
                {
                    while (_stack.Count > 0 && lineIndent < _stack.Peek().Indent)
                        CloseFrame(_stack.Pop());

                    if (_stack.Count == 0 || lineIndent != _stack.Peek().Indent)
                        Throw(lineStart, "Unexpected indentation.");

                    ParseKeyValueLine(lineStart, lineEnd, lineIndent);
                }

                while (_stack.Count > 0)
                    CloseFrame(_stack.Pop());
            }

            private void CloseFrame(Frame frame)
            {
                if (frame.Kind == Container.Object)
                    _writer.WriteEndObject();
                else
                    _writer.WriteEndArray();
            }

            private void ParseKeyValueLine(int lineStart, int lineEnd, int indent)
            {
                int contentStart = lineStart + indent;
                var line = _text.Slice(contentStart, lineEnd - contentStart);
                int colon = line.IndexOf(':');
                if (colon < 0)
                    Throw(lineStart, "Expected ':' in object member.");

                var keySpan = line.Slice(0, colon);
                WriteKey(keySpan, contentStart);

                var after = line.Slice(colon + 1);
                int ws = 0;
                while (ws < after.Length && after[ws] == ' ') ws++;
                var rest = after.Slice(ws);
                int restStart = contentStart + colon + 1 + ws;

                if (rest.Length == 0)
                {
                    AdvanceLine();
                    if (!TryPeekNonEmptyLine(out _, out var nextStart, out var nextEnd, out var nextIndent) || nextIndent <= indent)
                    {
                        _writer.WriteStartObject();
                        _writer.WriteEndObject();
                        return;
                    }

                    var lookahead = _text.Slice(nextStart + nextIndent, nextEnd - (nextStart + nextIndent));
                    if (IsArrayHeader(lookahead))
                    {
                        ParseArrayBlock(indent + _indentSize);
                        return;
                    }

                    _writer.WriteStartObject();
                    if (_stack.Count >= _options.MaxDepth)
                        Throw(lineStart, "Maximum depth exceeded.");
                    _stack.Push(new Frame(indent + _indentSize, Container.Object));
                    return;
                }

                if (IsArrayHeader(rest))
                {
                    AdvanceLine();
                    ParseArrayAfterHeader(rest, restStart, indent);
                    return;
                }

                WriteScalar(rest);
                AdvanceLine();
            }

            private void ParseArrayBlock(int headerIndent)
            {
                if (!TryPeekNonEmptyLine(out _, out var lineStart, out var lineEnd, out var indent))
                    Throw(_index, "Expected array header.");
                if (indent != headerIndent)
                    Throw(lineStart, "Array header must be indented one level deeper than its key.");

                var header = _text.Slice(lineStart + indent, lineEnd - (lineStart + indent));
                var (length, hasSchema, delimiter, hasTail) = ParseArrayHeader(header, lineStart + indent, out var tail, out var schemaColumns, out var schemaStart);
                AdvanceLine();

                _writer.WriteStartArray();
                if (!hasSchema)
                {
                    int produced = hasTail
                        ? EmitInlineList(tail, delimiter)
                        : EmitInlineArrayRows(headerIndent + _indentSize, delimiter);
                    ValidateArrayLength(lineStart, length, produced);
                }
                else
                {
                    int schemaCapacity = Math.Clamp(_options.MaxColumns, 1, 4096);
                    Span<ColumnInfo> schemaBuffer = stackalloc ColumnInfo[schemaCapacity];
                    int schemaCount = ParseSchemaColumns(schemaColumns, schemaStart, delimiter, schemaBuffer);
                    EmitUniformRows(headerIndent + _indentSize, length, schemaBuffer.Slice(0, schemaCount), delimiter);
                }
                _writer.WriteEndArray();
            }

            private void ParseArrayAfterHeader(ReadOnlySpan<char> header, int headerStart, int parentIndent)
            {
                var (length, hasSchema, delimiter, hasTail) = ParseArrayHeader(header, headerStart, out var tail, out var schemaColumns, out var schemaStart);
                _writer.WriteStartArray();
                if (!hasSchema)
                {
                    int produced = hasTail
                        ? EmitInlineList(tail, delimiter)
                        : EmitInlineArrayRows(parentIndent + _indentSize, delimiter);
                    ValidateArrayLength(headerStart, length, produced);
                }
                else
                {
                    int schemaCapacity = Math.Clamp(_options.MaxColumns, 1, 4096);
                    Span<ColumnInfo> schemaBuffer = stackalloc ColumnInfo[schemaCapacity];
                    int schemaCount = ParseSchemaColumns(schemaColumns, schemaStart, delimiter, schemaBuffer);
                    EmitUniformRows(parentIndent + _indentSize, length, schemaBuffer.Slice(0, schemaCount), delimiter);
                }
                _writer.WriteEndArray();
            }

            private (int? length, bool hasSchema, char delimiter, bool hasTail)
                ParseArrayHeader(
                    ReadOnlySpan<char> span,
                    int absoluteStart,
                    out ReadOnlySpan<char> tail,
                    out ReadOnlySpan<char> schemaColumns,
                    out int schemaStart)
            {
                int offset = 0;
                while (offset < span.Length && span[offset] == ' ')
                {
                    offset++;
                    absoluteStart++;
                }

                if (offset >= span.Length || span[offset] != '[')
                    Throw(absoluteStart, "Array header must begin with '['.");
                offset++;
                absoluteStart++;

                int remaining = span.Slice(offset).IndexOf(']');
                if (remaining < 0)
                    Throw(absoluteStart, "Unterminated array length.");

                var lenSpan = span.Slice(offset, remaining);
                int? length = null;
                var trimmedLen = Trim(lenSpan);
                if (trimmedLen.Length > 0 && !(trimmedLen.Length == 1 && trimmedLen[0] == '*'))
                {
                    if (!int.TryParse(trimmedLen, NumberStyles.None, CultureInfo.InvariantCulture, out int parsed) || parsed < 0)
                        Throw(absoluteStart, "Invalid array length.");
                    length = parsed;
                }

                offset += remaining + 1;
                absoluteStart += remaining + 1;

                var after = span.Slice(offset);
                SkipSpaces(ref after, ref absoluteStart);

                bool hasSchema = false;
                char delimiter = _options.DefaultDelimiter;
                schemaColumns = default;
                schemaStart = 0;

                if (after.Length > 0 && after[0] == '{')
                {
                    int close = after.Slice(1).IndexOf('}');
                    if (close < 0)
                        Throw(absoluteStart + 1, "Unterminated schema header.");

                    var headerContent = after.Slice(1, close);
                    delimiter = DetectDelimiter(headerContent, _options.DefaultDelimiter);
                    schemaColumns = headerContent;
                    schemaStart = absoluteStart + 1;
                    hasSchema = true;
                    offset += close + 2;
                    absoluteStart += close + 2;
                    after = span.Slice(offset);
                    SkipSpaces(ref after, ref absoluteStart);
                }

                if (after.Length == 0 || after[0] != ':')
                    Throw(absoluteStart, "Expected ':' after array header.");

                tail = TrimStart(after.Slice(1));
                return (length, hasSchema, delimiter, tail.Length > 0);
            }

            private int ParseSchemaColumns(ReadOnlySpan<char> header, int headerStart, char delimiter, scoped Span<ColumnInfo> destination)
            {
                int maxCols = destination.Length;
                Span<Range> slots = stackalloc Range[maxCols];
                bool needsUnescape;
                int count = SplitRow(header, delimiter, slots, out needsUnescape);
                if (count == 0)
                    Throw(headerStart, "Schema must declare at least one column.");
                if (count > _options.MaxColumns)
                    Throw(headerStart, "Schema exceeds configured column limit.");

                for (int i = 0; i < count; i++)
                {
                    var range = slots[i];
                    int start = range.Start.GetOffset(header.Length);
                    int end = range.End.GetOffset(header.Length);
                    (start, end) = TrimBounds(header, start, end);

                    bool quoted = end - start >= 2 && header[start] == '"' && header[end - 1] == '"';
                    if (quoted)
                    {
                        start++;
                        end--;
                    }

                    if (end < start)
                        end = start;

                    bool columnNeedsUnescape = quoted
                        && _options.JsonEscapes
                        && header.Slice(start, end - start).IndexOf('\\') >= 0;

                    destination[i] = new ColumnInfo
                    {
                        Start = headerStart + start,
                        Length = end - start,
                        NeedsUnescape = columnNeedsUnescape
                    };
                }
                return count;
            }

            private int EmitInlineArrayRows(int rowIndent, char delimiter)
            {
                int total = 0;
                int maxCols = Math.Clamp(_options.MaxColumns, 1, 4096);
                Span<Range> slots = stackalloc Range[maxCols];

                while (TryPeekNonEmptyLine(out _, out var lineStart, out var lineEnd, out var indent))
                {
                    if (indent < rowIndent)
                        break;
                    if (indent != rowIndent)
                        Throw(lineStart, "Inline list row indentation mismatch.");

                    var row = _text.Slice(lineStart + indent, lineEnd - (lineStart + indent));
                    AdvanceLine();

                    if (row.Length > 0 && row[0] == '-')
                        row = TrimStart(row.Slice(1));

                    bool needsUnescape;
                    int fields = SplitRow(row, delimiter, slots, out needsUnescape);
                    for (int i = 0; i < fields; i++)
                        WriteScalar(row[slots[i]]);
                    total += fields;
                }

                return total;
            }

            private int EmitInlineList(ReadOnlySpan<char> values, char delimiter)
            {
                if (values.Length == 0)
                    return 0;

                int maxCols = Math.Clamp(_options.MaxColumns, 1, 4096);
                Span<Range> slots = stackalloc Range[maxCols];
                bool needsUnescape;
                int count = SplitRow(values, delimiter, slots, out needsUnescape);
                for (int i = 0; i < count; i++)
                    WriteScalar(values[slots[i]]);
                return count;
            }

            private void EmitUniformRows(int rowIndent, int? length, scoped ReadOnlySpan<ColumnInfo> schema, char delimiter)
            {
                int count = 0;
                Span<Range> slots = stackalloc Range[Math.Max(schema.Length, 1)];

                while (TryPeekNonEmptyLine(out _, out var lineStart, out var lineEnd, out var indent))
                {
                    if (indent < rowIndent)
                        break;
                    if (indent != rowIndent)
                        Throw(lineStart, "Uniform row indentation mismatch.");

                    var row = _text.Slice(lineStart + indent, lineEnd - (lineStart + indent));
                    AdvanceLine();

                    bool needsUnescape;
                    int found = SplitRow(row, delimiter, slots, out needsUnescape);
                    if (found != schema.Length)
                        Throw(lineStart, $"Row has {found} fields; expected {schema.Length}.");

                    _writer.WriteStartObject();
                    for (int i = 0; i < schema.Length; i++)
                    {
                        var column = schema[i];
                        WriteSchemaProperty(in column);
                        WriteScalar(row[slots[i]]);
                    }
                    _writer.WriteEndObject();

                    count++;
                    if (length is int expected && count == expected)
                        break;
                }

                if (length is int declared && count != declared)
                    Throw(rowIndent, $"Array length mismatch: expected {declared}, got {count}.");
            }

            private void WriteKey(ReadOnlySpan<char> keySpan, int absoluteStart)
            {
                keySpan = Trim(keySpan);
                if (keySpan.Length == 0)
                    Throw(absoluteStart, "Empty key.");

                if (keySpan[0] == '"')
                {
                    if (keySpan.Length < 2 || keySpan[^1] != '"')
                        Throw(absoluteStart, "Unterminated quoted key.");
                    var inner = keySpan.Slice(1, keySpan.Length - 2);
                    if (_options.JsonEscapes && inner.IndexOf('\\') >= 0)
                    {
                        char[]? rented = null;
                        Span<char> buffer = inner.Length <= 512
                            ? stackalloc char[inner.Length]
                            : (rented = ArrayPool<char>.Shared.Rent(inner.Length));
                        int written = JsonUnescape(inner, buffer);
                        _writer.WritePropertyName(buffer.Slice(0, written));
                        if (rented is not null)
                            ArrayPool<char>.Shared.Return(rented);
                    }
                    else
                    {
                        _writer.WritePropertyName(inner);
                    }
                    return;
                }

                for (int i = 0; i < keySpan.Length; i++)
                {
                    char c = keySpan[i];
                    if (c == ':' || c == '\r' || c == '\n')
                        Throw(absoluteStart + i, "Illegal character in key.");
                }

                _writer.WritePropertyName(keySpan);
            }

            private void WriteSchemaProperty(in ColumnInfo column)
            {
                var name = _text.Slice(column.Start, column.Length);
                if (!column.NeedsUnescape)
                {
                    _writer.WritePropertyName(name);
                    return;
                }

                char[]? rented = null;
                Span<char> buffer = column.Length <= 1024
                    ? stackalloc char[column.Length]
                    : (rented = ArrayPool<char>.Shared.Rent(column.Length));
                int written = JsonUnescape(name, buffer);
                _writer.WritePropertyName(buffer.Slice(0, written));
                if (rented is not null)
                    ArrayPool<char>.Shared.Return(rented);
            }

            private void WriteScalar(ReadOnlySpan<char> value)
            {
                value = Trim(value);
                if (value.Length == 0)
                {
                    _writer.WriteStringValue(ReadOnlySpan<char>.Empty);
                    return;
                }

                if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
                {
                    var inner = value.Slice(1, value.Length - 2);
                    if (_options.JsonEscapes && inner.IndexOf('\\') >= 0)
                    {
                        char[]? rented = null;
                        Span<char> buffer = inner.Length <= 1024
                            ? stackalloc char[inner.Length]
                            : (rented = ArrayPool<char>.Shared.Rent(inner.Length));
                        int written = JsonUnescape(inner, buffer);
                        _writer.WriteStringValue(buffer.Slice(0, written));
                        if (rented is not null)
                            ArrayPool<char>.Shared.Return(rented);
                    }
                    else
                    {
                        _writer.WriteStringValue(inner);
                    }
                    return;
                }

                if (value.Length == 4 && value.Equals("null".AsSpan(), StringComparison.Ordinal))
                {
                    _writer.WriteNullValue();
                    return;
                }

                if (value.Length == 4 && value.Equals("true".AsSpan(), StringComparison.Ordinal))
                {
                    _writer.WriteBooleanValue(true);
                    return;
                }

                if (value.Length == 5 && value.Equals("false".AsSpan(), StringComparison.Ordinal))
                {
                    _writer.WriteBooleanValue(false);
                    return;
                }

                if (LooksNumber(value) && TryWriteNumber(value))
                    return;

                _writer.WriteStringValue(value);
            }

            private bool TryWriteNumber(ReadOnlySpan<char> value)
            {
                if (value.IndexOfAny('.', 'e', 'E') >= 0)
                {
                    if (double.TryParse(value, NumberStyles.Float, _options.Culture, out double d))
                    {
                        _writer.WriteNumberValue(d);
                        return true;
                    }
                }
                else
                {
                    if (long.TryParse(value, NumberStyles.Integer, _options.Culture, out long l))
                    {
                        _writer.WriteNumberValue(l);
                        return true;
                    }
                }
                return false;
            }

            private static bool LooksNumber(ReadOnlySpan<char> value)
            {
                if (value.IsEmpty)
                    return false;
                char c = value[0];
                return c == '-' || c == '+' || char.IsDigit(c);
            }

            private static int SplitRow(ReadOnlySpan<char> line, char delimiter, Span<Range> slots, out bool needsUnescape)
            {
                try
                {
                    return TeonSimd.SplitRow(line, delimiter, slots, slots.Length, out needsUnescape);
                }
                catch (FormatException ex)
                {
                    throw new TeonParseException(ex.Message, 0, 0, null, ex);
                }
            }

            private bool TryPeekNonEmptyLine(out ReadOnlySpan<char> line, out int lineStart, out int lineEnd, out int indent)
            {
                int idx = _index;
                while (idx < _length)
                {
                    int start = idx;
                    while (idx < _length && _text[idx] != '\n' && _text[idx] != '\r') idx++;
                    int end = idx;
                    if (idx < _length && _text[idx] == '\r') idx++;
                    if (idx < _length && _text[idx] == '\n') idx++;

                    int spaces = 0;
                    int p = start;
                    while (p < end && _text[p] == ' ')
                    {
                        spaces++;
                        p++;
                    }
                    if (p < end && _text[p] == '\t' && _options.DisallowTabIndent)
                        Throw(p, "Tabs are not allowed in indentation.");
                    if (spaces % _indentSize != 0)
                        Throw(start, $"Indentation must be a multiple of {_indentSize}.");

                    var contentLength = end - p;
                    if (contentLength == 0)
                    {
                        _index = idx;
                        continue;
                    }

                    var content = _text.Slice(p, contentLength);
                    if (_options.AllowComments && content[0] == '#')
                    {
                        _index = idx;
                        continue;
                    }

                    line = _text.Slice(start, end - start);
                    lineStart = start;
                    lineEnd = end;
                    indent = spaces;
                    _index = start;
                    return true;
                }

                line = default;
                lineStart = lineEnd = indent = 0;
                return false;
            }

            private void AdvanceLine()
            {
                int idx = _index;
                while (idx < _length && _text[idx] != '\n' && _text[idx] != '\r') idx++;
                if (idx < _length && _text[idx] == '\r') idx++;
                if (idx < _length && _text[idx] == '\n') idx++;
                _index = idx;
            }

            private static bool IsArrayHeader(ReadOnlySpan<char> span)
            {
                int i = 0;
                while (i < span.Length && span[i] == ' ') i++;
                if (i >= span.Length || span[i] != '[')
                    return false;
                int close = span.Slice(i).IndexOf(']');
                if (close < 0)
                    return false;
                return span.Slice(i + close).IndexOf(':') >= 0;
            }

            private void ValidateArrayLength(int position, int? declared, int actual)
            {
                if (declared is int expected && expected != actual)
                    Throw(position, $"Array length mismatch: expected {expected}, got {actual}.");
            }

            private static char DetectDelimiter(ReadOnlySpan<char> header, char fallback)
            {
                int commas = 0, pipes = 0, tabs = 0;
                for (int i = 0; i < header.Length; i++)
                {
                    char c = header[i];
                    if (c == ',') commas++;
                    else if (c == '|') pipes++;
                    else if (c == '\t') tabs++;
                }
                if (pipes > commas && pipes >= tabs) return '|';
                if (tabs > commas && tabs > pipes) return '\t';
                return commas > 0 ? ',' : fallback;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private static void SkipSpaces(ref ReadOnlySpan<char> span, ref int absoluteStart)
            {
                int i = 0;
                while (i < span.Length && span[i] == ' ')
                {
                    i++;
                    absoluteStart++;
                }
                span = span.Slice(i);
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private static ReadOnlySpan<char> Trim(ReadOnlySpan<char> span)
            {
                int start = 0;
                int end = span.Length;
                while (start < end && span[start] == ' ') start++;
                while (end > start && span[end - 1] == ' ') end--;
                return span.Slice(start, end - start);
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private static ReadOnlySpan<char> TrimStart(ReadOnlySpan<char> span)
            {
                int start = 0;
                while (start < span.Length && span[start] == ' ') start++;
                return span.Slice(start);
            }

            private static (int, int) TrimBounds(ReadOnlySpan<char> source, int start, int end)
            {
                while (start < end && source[start] == ' ') start++;
                while (end > start && source[end - 1] == ' ') end--;
                return (start, end);
            }

            private void Throw(int absolutePosition, string message)
                => throw new TeonParseException(message, line: 0, column: absolutePosition + 1);

            private static int JsonUnescape(ReadOnlySpan<char> source, Span<char> destination)
            {
                int written = 0;
                for (int i = 0; i < source.Length; i++)
                {
                    char c = source[i];
                    if (c != '\\')
                    {
                        destination[written++] = c;
                        continue;
                    }

                    if (++i >= source.Length)
                        throw new FormatException("Bad escape sequence.");

                    c = source[i];
                    switch (c)
                    {
                        case '"': destination[written++] = '"'; break;
                        case '\\': destination[written++] = '\\'; break;
                        case 'n': destination[written++] = '\n'; break;
                        case 'r': destination[written++] = '\r'; break;
                        case 't': destination[written++] = '\t'; break;
                        case 'b': destination[written++] = '\b'; break;
                        case 'f': destination[written++] = '\f'; break;
                        case 'u':
                            if (i + 4 >= source.Length)
                                throw new FormatException("Bad \\u escape.");
                            destination[written++] = (char)ParseHex16(source.Slice(i + 1, 4));
                            i += 4;
                            break;
                        default:
                            throw new FormatException($"Unsupported escape \\{c}");
                    }
                }
                return written;
            }

            private static int ParseHex16(ReadOnlySpan<char> hex)
            {
                int value = 0;
                for (int i = 0; i < 4; i++)
                {
                    int digit = hex[i] switch
                    {
                        >= '0' and <= '9' => hex[i] - '0',
                        >= 'a' and <= 'f' => hex[i] - 'a' + 10,
                        >= 'A' and <= 'F' => hex[i] - 'A' + 10,
                        _ => -1
                    };
                    if (digit < 0)
                        throw new FormatException("Bad hex digit.");
                    value = (value << 4) | digit;
                }
                return value;
            }
        }
    }
}
