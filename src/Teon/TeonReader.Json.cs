using System;
using System.Buffers;
using System.Globalization;
using System.Text.Json;

namespace Teon
{
    public static partial class TeonReader
    {
        /// <summary>
        /// Parse TEON to a JsonDocument using a streaming SAX pipeline. This avoids building the DOM
        /// and keeps allocations on par with System.Text.Json.Parse.
        /// </summary>
        public static JsonDocument ParseToJsonDocument(string teon, ArrayBufferWriter<byte>? reusableBuffer = null, TeonOptions? options = null)
        {
            options ??= TeonOptions.Default;
            var buffer = reusableBuffer ?? new ArrayBufferWriter<byte>(4096);
            buffer.Clear();
            using var writer = new Utf8JsonWriter(buffer);
            var sax = new SaxTeonParser(teon.AsSpan(), options, writer);
            sax.Run();
            writer.Flush();
            return JsonDocument.Parse(buffer.WrittenMemory);
        }

        private ref struct SaxTeonParser
        {
            private readonly ReadOnlySpan<char> _text;
            private int _index;
            private readonly Utf8JsonWriter _writer;
            private readonly TeonOptions _opt;
            private bool _hasBuffered;
            private int _bufferStart;
            private int _bufferLength;

            public SaxTeonParser(ReadOnlySpan<char> text, TeonOptions opt, Utf8JsonWriter writer)
            {
                _text = text;
                _opt = opt;
                _writer = writer;
                _index = 0;
                _hasBuffered = false;
                _bufferStart = 0;
                _bufferLength = 0;
            }

            public void Run()
            {
                SkipBomAndBlank();
                if (_opt.AllowDirectives && TryPeekNonEmptyLine(out _, out _))
                {
                    var trimmed = CurrentLineSpan().TrimStart();
                    if (trimmed.StartsWith("!teon", StringComparison.Ordinal))
                        ConsumeLine();
                }

                _writer.WriteStartObject();
                EmitObjectBody(0);
                _writer.WriteEndObject();
            }

            private void EmitObjectBody(int baseIndent)
            {
                while (TryPeekNonEmptyLine(out var indent, out var firstNonWs))
                {
                    var line = CurrentLineSpan();
                    if (indent < baseIndent) return;
                    if (indent > baseIndent)
                        throw new FormatException("Unexpected indentation (object member must align with parent).");

                    ConsumeLine();
                    var rest = line.Slice(firstNonWs);
                    if (rest.Length == 0) continue;

                    int colon = rest.IndexOf(':');
                    if (colon < 0) throw new FormatException("Expected ':' in object member.");
                    var keySpan = rest.Slice(0, colon).Trim();
                    if (keySpan.Length == 0) continue;
                    WritePropertyName(keySpan);

                    var after = rest.Slice(colon + 1);
                    var trimmed = after.TrimStart();
                    if (trimmed.Length == 0)
                    {
                        if (!TryPeekNonEmptyLine(out var childIndent, out var childStart) || childIndent <= baseIndent)
                        {
                            _writer.WriteStartObject();
                            _writer.WriteEndObject();
                            continue;
                        }

                        var lookSpan = CurrentLineSpan().Slice(childStart);
                        if (IsArrayHeader(lookSpan))
                        {
                            ConsumeLine();
                            EmitArrayAfterHeader(lookSpan, childIndent + _opt.IndentSize);
                        }
                        else
                        {
                            _writer.WriteStartObject();
                            EmitObjectBody(baseIndent + _opt.IndentSize);
                            _writer.WriteEndObject();
                        }
                    }
                    else
                    {
                        if (IsArrayHeader(trimmed))
                        {
                            EmitArrayAfterHeader(trimmed, baseIndent + _opt.IndentSize);
                        }
                        else
                        {
                            EmitScalar(trimmed);
                        }
                    }
                }
            }

            private void EmitArrayAfterHeader(ReadOnlySpan<char> header, int rowIndent)
            {
                ParseArrayHeader(header, out var length, out var schema, out var delimiter, out var tail);

                if (schema is null && tail.Length > 0)
                {
                    _writer.WriteStartArray();
                    EmitInlineList(tail, delimiter);
                    _writer.WriteEndArray();
                    return;
                }

                EmitArrayRows(rowIndent, length, schema, delimiter);
            }

            private void EmitArrayRows(int rowIndent, int? length, string[]? schema, char delimiter)
            {
                if (schema is not null)
                {
                    EmitUniformArray(rowIndent, length, schema, delimiter);
                }
                else
                {
                    EmitListArray(rowIndent, length, delimiter);
                }
            }

            private void EmitUniformArray(int rowIndent, int? length, string[] schema, char delimiter)
            {
                _writer.WriteStartArray();
                int count = 0;
                Range[] rented = ArrayPool<Range>.Shared.Rent(schema.Length);
                Span<Range> slots = rented.AsSpan(0, schema.Length);

                try
                {
                    while (TryPeekNonEmptyLine(out var indent, out var start))
                    {
                        var line = CurrentLineSpan();
                        if (indent < rowIndent) break;
                        if (indent != rowIndent)
                            throw new FormatException("Uniform row must match array row indentation.");
                        ConsumeLine();

                        var rowSpan = line.Slice(start);
                        bool needsUnescape;
                        int found = TeonSimd.SplitRow(rowSpan, delimiter, slots, schema.Length, out needsUnescape);
                        if (found != schema.Length)
                            throw new FormatException($"Row has {found} columns but schema has {schema.Length}.");

                        _writer.WriteStartObject();
                        for (int c = 0; c < schema.Length; c++)
                        {
                            _writer.WritePropertyName(schema[c]);
                            EmitFieldScalar(rowSpan[slots[c]], needsUnescape);
                        }
                        _writer.WriteEndObject();

                        count++;
                        if (length is int L && count == L) break;
                    }

                    if (length is int expected && count != expected)
                        throw new FormatException($"Array length mismatch: expected {expected}, got {count}.");
                }
                finally
                {
                    ArrayPool<Range>.Shared.Return(rented);
                }

                _writer.WriteEndArray();
            }

            private void EmitListArray(int rowIndent, int? length, char delimiter)
            {
                _writer.WriteStartArray();
                int count = 0;
                while (TryPeekNonEmptyLine(out var indent, out var start))
                {
                    var line = CurrentLineSpan();
                    if (indent < rowIndent) break;
                    if (indent != rowIndent)
                        throw new FormatException("List item indentation mismatch.");
                    ConsumeLine();

                    var span = line.Slice(start);
                    if (!span.IsEmpty && span[0] == '-')
                        span = span.Slice(1).TrimStart();

                    if (span.Length == 0)
                    {
                        if (!TryPeekNonEmptyLine(out var childIndent, out var childStart) || childIndent <= rowIndent)
                        {
                            _writer.WriteNullValue();
                            continue;
                        }

                        var lookSpan = CurrentLineSpan().Slice(childStart);
                        if (IsArrayHeader(lookSpan))
                        {
                            ConsumeLine();
                            EmitArrayAfterHeader(lookSpan, childIndent + _opt.IndentSize);
                        }
                        else
                        {
                            _writer.WriteStartObject();
                            EmitObjectBody(rowIndent + _opt.IndentSize);
                            _writer.WriteEndObject();
                        }
                    }
                    else
                    {
                        if (IsArrayHeader(span))
                        {
                            EmitArrayAfterHeader(span, rowIndent + _opt.IndentSize);
                        }
                        else
                        {
                            EmitScalar(span);
                        }
                    }

                    count++;
                    if (length is int L && count == L) break;
                }

                if (length is int expected && count != expected)
                    throw new FormatException($"Array length mismatch: expected {expected}, got {count}.");

                _writer.WriteEndArray();
            }

            private void EmitInlineList(ReadOnlySpan<char> values, char delimiter)
            {
                Range[] rented = ArrayPool<Range>.Shared.Rent(_opt.MaxColumns);
                Span<Range> sliceSpan = rented.AsSpan(0, _opt.MaxColumns);

                try
                {
                    bool needsUnescape;
                    int found = TeonSimd.SplitRow(values, delimiter, sliceSpan, _opt.MaxColumns, out needsUnescape);
                    for (int i = 0; i < found; i++)
                        EmitFieldScalar(values[sliceSpan[i]], needsUnescape);
                }
                finally
                {
                    ArrayPool<Range>.Shared.Return(rented);
                }
            }

            private void EmitScalar(ReadOnlySpan<char> span)
            {
                span = span.Trim();
                if (span.Length == 0)
                {
                    _writer.WriteStringValue(string.Empty);
                    return;
                }

                if (span[0] == '"' && span.Length >= 2 && span[^1] == '"')
                {
                    var inner = span.Slice(1, span.Length - 2);
                    if (inner.IndexOf('\\') >= 0)
                        _writer.WriteStringValue(TeonSimd.JsonUnescape(inner));
                    else
                        _writer.WriteStringValue(inner);
                    return;
                }

                if (span.Length == 4 && span.Equals("null".AsSpan(), StringComparison.Ordinal)) { _writer.WriteNullValue(); return; }
                if (span.Length == 4 && span.Equals("true".AsSpan(), StringComparison.Ordinal)) { _writer.WriteBooleanValue(true); return; }
                if (span.Length == 5 && span.Equals("false".AsSpan(), StringComparison.Ordinal)) { _writer.WriteBooleanValue(false); return; }

                if (TryParseNumber(span, out bool isInteger, out long intValue, out double doubleValue))
                {
                    if (isInteger) _writer.WriteNumberValue(intValue);
                    else _writer.WriteNumberValue(doubleValue);
                    return;
                }

                _writer.WriteStringValue(span);
            }

            private void EmitFieldScalar(ReadOnlySpan<char> span, bool rowNeedsUnescape)
            {
                if (span.Length == 0)
                {
                    _writer.WriteStringValue(string.Empty);
                    return;
                }

                if (span.Length == 4 && span.Equals("null".AsSpan(), StringComparison.Ordinal)) { _writer.WriteNullValue(); return; }
                if (span.Length == 4 && span.Equals("true".AsSpan(), StringComparison.Ordinal)) { _writer.WriteBooleanValue(true); return; }
                if (span.Length == 5 && span.Equals("false".AsSpan(), StringComparison.Ordinal)) { _writer.WriteBooleanValue(false); return; }

                if (TryParseNumber(span, out bool isInteger, out long intValue, out double doubleValue))
                {
                    if (isInteger) _writer.WriteNumberValue(intValue);
                    else _writer.WriteNumberValue(doubleValue);
                    return;
                }

                if (rowNeedsUnescape && span.IndexOf('\\') >= 0)
                {
                    _writer.WriteStringValue(TeonSimd.JsonUnescape(span));
                }
                else
                {
                    _writer.WriteStringValue(span);
                }
            }

            private void WritePropertyName(ReadOnlySpan<char> keySpan)
            {
                keySpan = keySpan.Trim();
                if (keySpan.Length == 0) throw new FormatException("Empty key.");
                if (keySpan[0] == '"')
                {
                    if (keySpan.Length < 2 || keySpan[^1] != '"')
                        throw new FormatException("Unterminated quoted key.");
                    var inner = keySpan.Slice(1, keySpan.Length - 2);
                    var key = _opt.JsonEscapes ? TeonSimd.JsonUnescape(inner) : new string(inner);
                    _writer.WritePropertyName(key);
                    return;
                }

                for (int i = 0; i < keySpan.Length; i++)
                {
                    char c = keySpan[i];
                    if (c == ':' || c == '\r' || c == '\n')
                        throw new FormatException("Illegal character in key.");
                }

                _writer.WritePropertyName(keySpan);
            }

            private void ParseArrayHeader(ReadOnlySpan<char> span, out int? length, out string[]? schema, out char delimiter, out ReadOnlySpan<char> tail)
            {
                length = null;
                schema = null;
                delimiter = _opt.DefaultDelimiter;

                if (span.IsEmpty || span[0] != '[') throw new FormatException("Array header must begin with '['.");
                int rb = span.Slice(1).IndexOf(']');
                if (rb < 0) throw new FormatException("Unterminated array length.");
                rb += 1;
                var lenSpan = span.Slice(1, rb - 1).Trim();
                if (lenSpan.Length > 0 && !lenSpan.SequenceEqual("*".AsSpan()))
                {
                    if (!int.TryParse(lenSpan, NumberStyles.None, CultureInfo.InvariantCulture, out int parsed) || parsed < 0)
                        throw new FormatException("Invalid array length.");
                    length = parsed;
                }

                var after = span.Slice(rb).TrimStart();
                if (after.Length > 0 && after[0] == '{')
                {
                    int close = after.Slice(1).IndexOf('}');
                    if (close < 0) throw new FormatException("Unterminated schema header.");
                    var header = after.Slice(1, close);
                    delimiter = DetectDelimiter(header);
                    var cols = header.ToString().Split(delimiter, StringSplitOptions.None | StringSplitOptions.TrimEntries);
                    if (cols.Length == 0) throw new FormatException("Empty schema.");
                    if (cols.Length > _opt.MaxColumns) throw new FormatException("Too many schema columns.");
                    schema = cols;
                    after = after.Slice(close + 1).TrimStart();
                }

                if (after.Length == 0 || after[0] != ':')
                    throw new FormatException("Expected ':' after array header.");

                tail = after.Slice(1).TrimStart();
            }

            private static char DetectDelimiter(ReadOnlySpan<char> header)
            {
                int commas = 0, pipes = 0, tabs = 0;
                foreach (char c in header)
                {
                    if (c == ',') commas++;
                    else if (c == '|') pipes++;
                    else if (c == '\t') tabs++;
                }
                if (pipes > commas && pipes >= tabs) return '|';
                if (tabs > commas && tabs > pipes) return '\t';
                return ',';
            }

            private static bool TryParseNumber(ReadOnlySpan<char> s, out bool isInteger, out long intValue, out double doubleValue)
            {
                isInteger = false;
                intValue = 0;
                doubleValue = 0;
                if (s.IsEmpty || (!char.IsDigit(s[0]) && s[0] != '-' && s[0] != '+'))
                    return false;

                if (s.IndexOfAny('.', 'e', 'E') >= 0)
                {
                    if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out doubleValue))
                    {
                        return true;
                    }
                }
                else
                {
                    if (long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out intValue))
                    {
                        isInteger = true;
                        return true;
                    }
                }
                return false;
            }

            private static bool IsArrayHeader(ReadOnlySpan<char> span)
            {
                if (span.IsEmpty || span[0] != '[') return false;
                int rb = span.Slice(1).IndexOf(']');
                if (rb < 0) return false;
                return span.IndexOf(':') >= 0;
            }

            private void SkipBomAndBlank()
            {
                if (_text.Length > 0 && _text[0] == '\ufeff')
                    _index = 1;
                while (_index < _text.Length && (_text[_index] == '\r' || _text[_index] == '\n'))
                    _index++;
            }

            private bool TryPeekNonEmptyLine(out int indent, out int firstNonWs)
            {
                if (_hasBuffered)
                {
                    indent = CountIndent(CurrentLineSpan(), out firstNonWs);
                    return true;
                }

                while (_index < _text.Length)
                {
                    int start = _index;
                    int end = start;
                    while (end < _text.Length && _text[end] != '\n') end++;
                    int len = end - start;
                    if (len > 0 && _text[end - 1] == '\r') len--;
                    var candidate = _text.Slice(start, len);
                    _index = end < _text.Length ? end + 1 : end;

                    var trimmed = candidate.TrimStart();
                    if (trimmed.Length == 0) continue;
                    if (_opt.AllowComments && trimmed[0] == '#') continue;

                    _bufferStart = start;
                    _bufferLength = len;
                    _hasBuffered = true;

                    indent = CountIndent(candidate, out firstNonWs);
                    return true;
                }
                indent = firstNonWs = 0;
                return false;
            }

            private ReadOnlySpan<char> CurrentLineSpan() => _text.Slice(_bufferStart, _bufferLength);

            private int CountIndent(ReadOnlySpan<char> line, out int firstNonWs)
            {
                int spaces = 0;
                int i = 0;
                for (; i < line.Length; i++)
                {
                    char c = line[i];
                    if (c == ' ') spaces++;
                    else if (c == '\t')
                    {
                        if (_opt.DisallowTabIndent) throw new FormatException("Tabs are not allowed in indentation.");
                        spaces += 4;
                    }
                    else break;
                }

                if (spaces % _opt.IndentSize != 0)
                    throw new FormatException($"Indentation must be a multiple of {_opt.IndentSize}.");
                firstNonWs = i;
                return spaces;
            }

            private void ConsumeLine() => _hasBuffered = false;
        }
    }
}
