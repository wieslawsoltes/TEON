// TeonReader.cs
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Linq;
using System.Text;

namespace Teon
{
    public interface ITeonVisitor
    {
        // Object
        void OnObjectStart(string? key);
        void OnObjectProperty(string key, TeonNode value); // scalar/array/object - for scalars writer may call this directly
        void OnObjectEnd();

        // Array
        void OnArrayStart(string? key, int? length, string[]? schema);
        void OnArrayItem(TeonNode value);
        void OnArrayEnd();

        // Scalars
        void OnScalar(string? key, TeonNode scalar);
    }

    public static partial class TeonReader
    {
        public static TeonNode Parse(string text, TeonOptions? options = null)
        {
            options ??= TeonOptions.Default;
            using var sr = new StringReader(text);
            return Parse(sr, options);
        }

        public static TeonNode Parse(Stream utf8Stream, TeonOptions? options = null)
        {
            options ??= TeonOptions.Default;
            using var tr = new StreamReader(utf8Stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 1 << 16, leaveOpen: true);
            return Parse(tr, options);
        }

        public static async Task ParseAsync(Stream utf8Stream, ITeonVisitor visitor, TeonOptions? options = null, CancellationToken cancel = default)
        {
            options ??= TeonOptions.Default;
            using var tr = new StreamReader(utf8Stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 1 << 16, leaveOpen: true);
            await ParseAsync(tr, visitor, options, cancel).ConfigureAwait(false);
        }

        public static TeonNode Parse(TextReader reader, TeonOptions? options = null)
        {
            options ??= TeonOptions.Default;
            var p = new Parser(reader, options);
            return p.ParseDocument();
        }

        public static async Task ParseAsync(TextReader reader, ITeonVisitor visitor, TeonOptions? options = null, CancellationToken cancel = default)
        {
            options ??= TeonOptions.Default;
            var p = new Parser(reader, options);
            await p.ParseDocumentAsync(visitor, cancel).ConfigureAwait(false);
        }

        // ----------------- Implementation -----------------
        private sealed class Parser
        {
            private readonly TextReader _reader;
            private readonly TeonOptions _opt;
            private readonly Dictionary<string, string> _keyIntern = new(StringComparer.Ordinal);

            private string? _buffered;
            private int _lineNo = 0;
            private int _currentIndent = 0;
            private readonly Stack<int> _indentStack = new();
            private char _delimiter;

            private const int SmallIntMin = -16;
            private const int SmallIntMax = 256;
            private static readonly TeonNumber[] s_smallIntCache = CreateSmallIntCache();

            private readonly record struct RowSlice(string Line, int Start, int Length)
            {
                public ReadOnlySpan<char> AsSpan() => Line.AsSpan(Start, Length);
            }

            public Parser(TextReader reader, TeonOptions opt)
            {
                _reader = reader;
                _opt = opt;
                _delimiter = opt.DefaultDelimiter;
                _indentStack.Push(0);
            }

            public TeonNode ParseDocument()
            {
                // Optional directive
                string? line = PeekNonEmptyLine();
                if (line is not null && _opt.AllowDirectives && line.TrimStart().StartsWith("!teon", StringComparison.Ordinal))
                {
                    ConsumeLine();
                    ApplyDirective(line);
                }

                // Decide top-level: build an object that collects key/values
                var root = new TeonObject();
                ParseObjectBody(root, baseIndent: _indentStack.Peek());
                return root;
            }

            public async Task ParseDocumentAsync(ITeonVisitor visitor, CancellationToken cancel)
            {
                string? line = PeekNonEmptyLine();
                if (line is not null && _opt.AllowDirectives && line.TrimStart().StartsWith("!teon", StringComparison.Ordinal))
                {
                    ConsumeLine();
                    ApplyDirective(line);
                }

                visitor.OnObjectStart(null);
                await ParseObjectBodyAsync(visitor, baseIndent: _indentStack.Peek(), cancel).ConfigureAwait(false);
                visitor.OnObjectEnd();
            }

            private void ApplyDirective(string line)
            {
                // !teon v=1 indent=2 delim=,
                var parts = line.Trim().Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                for (int i = 1; i < parts.Length; i++)
                {
                    var kv = parts[i].Split('=', 2);
                    if (kv.Length != 2) continue;
                    var k = kv[0]; var v = kv[1];
                    if (k.Equals("indent", StringComparison.OrdinalIgnoreCase) && int.TryParse(v, out int ind) && ind > 0 && ind <= 8)
                        _currentIndent = ind; // initial expectation
                    if (k.Equals("delim", StringComparison.OrdinalIgnoreCase) && v.Length == 1)
                        _delimiter = v[0];
                }
                if (_currentIndent == 0) _currentIndent = _opt.IndentSize;
            }

            private void ParseObjectBody(TeonObject target, int baseIndent)
            {
                while (true)
                {
                    string? line = PeekNonEmptyLine();
                    if (line is null) return;

                    int indent = CountIndent(line);
                    if (indent < baseIndent) return;  // block finished
                    if (indent > baseIndent)
                        throw Error("Unexpected indentation (object member must align with parent).", line, indent + 1);

                    ConsumeLine(); // we're taking this line
                    if (_opt.AllowComments && IsCommentOrBlank(line)) continue;

                    // parse "key: ..." or "key:" starting block  OR array header line
                    ParseKeyedLineIntoObject(target, line, baseIndent);
                }
            }

            private async Task ParseObjectBodyAsync(ITeonVisitor visitor, int baseIndent, CancellationToken cancel)
            {
                while (true)
                {
                    cancel.ThrowIfCancellationRequested();
                    string? line = PeekNonEmptyLine();
                    if (line is null) return;

                    int indent = CountIndent(line);
                    if (indent < baseIndent) return;
                    if (indent > baseIndent)
                        throw Error("Unexpected indentation (object member must align with parent).", line, indent + 1);

                    ConsumeLine();
                    if (_opt.AllowComments && IsCommentOrBlank(line)) continue;

                    await ParseKeyedLineIntoVisitor(visitor, line, baseIndent, cancel).ConfigureAwait(false);
                }
            }

            private void ParseKeyedLineIntoObject(TeonObject target, string line, int baseIndent)
            {
                var span = line.AsSpan();
                int colon = span.IndexOf(':');
                if (colon < 0) throw Error("Expected ':' in object member.", line, 1);

                // Key (may be quoted)
                string key = ParseKey(span.Slice(0, colon).Trim(), line, colon);
                var after = span.Slice(colon + 1);
                int leading = CountLeadingWhitespace(after);
                if (leading == after.Length)
                {
                    // nested block (object, array, or uniform array)
                    string? look = PeekNonEmptyLine();
                    if (look is null) { target.Add(key, new TeonObject()); return; }
                    int childIndent = CountIndent(look);
                    if (childIndent <= baseIndent) { target.Add(key, new TeonObject()); return; }

                    // Determine if starts with array header: KEY? [N]...
                    if (IsArrayHeader(look.AsSpan(CountIndent(look))))
                    {
                        var arr = ParseArrayBlock(key, baseIndent + _opt.IndentSize);
                        target.Add(key, arr);
                    }
                    else
                    {
                        var child = new TeonObject();
                        target.Add(key, child);
                        ParseObjectBody(child, baseIndent + _opt.IndentSize);
                    }
                }
                else
                {
                    // inline scalar OR inline array/list
                    var rest = after.Slice(leading);
                    int valueAbsStart = colon + 1 + leading;
                    if (IsArrayHeader(rest))
                    {
                        // inline array (values on same line OR rows indented)
                        var arr = ParseArrayAfterHeader(rest, line, valueAbsStart, baseIndent);
                        target.Add(key, arr);
                    }
                    else
                    {
                        TeonNode value = ParseScalarInline(rest, line, valueAbsStart);
                        target.Add(key, value);
                    }
                }
            }

            private async Task ParseKeyedLineIntoVisitor(ITeonVisitor visitor, string line, int baseIndent, CancellationToken cancel)
            {
                var span = line.AsSpan();
                int colon = span.IndexOf(':');
                if (colon < 0) throw Error("Expected ':' in object member.", line, 1);

                string key = ParseKey(span.Slice(0, colon).Trim(), line, colon);
                var after = span.Slice(colon + 1);
                int leading = CountLeadingWhitespace(after);
                if (leading == after.Length)
                {
                    string? look = PeekNonEmptyLine();
                    if (look is null || CountIndent(look) <= baseIndent)
                    {
                        visitor.OnObjectProperty(key, new TeonObject()); // empty object
                        return;
                    }

                    if (IsArrayHeader(look.AsSpan(CountIndent(look))))
                    {
                        await ParseArrayBlockAsync(visitor, key, baseIndent + _opt.IndentSize, cancel).ConfigureAwait(false);
                    }
                    else
                    {
                        visitor.OnObjectStart(key);
                        await ParseObjectBodyAsync(visitor, baseIndent + _opt.IndentSize, cancel).ConfigureAwait(false);
                        visitor.OnObjectEnd();
                    }
                }
                else
                {
                    var rest = after.Slice(leading);
                    int valueAbsStart = colon + 1 + leading;
                    if (IsArrayHeader(rest))
                    {
                        var arr = ParseArrayAfterHeader(rest, line, valueAbsStart, baseIndent);
                        visitor.OnObjectProperty(key, arr);
                    }
                    else
                    {
                        TeonNode value = ParseScalarInline(rest, line, valueAbsStart);
                        visitor.OnObjectProperty(key, value);
                    }
                }
            }

            private bool IsArrayHeader(ReadOnlySpan<char> span)
            {
                // MATCH:  [N]  OR  [*]  optionally followed by {schema}
                // with optional key already consumed
                int lb = span.IndexOf('[');
                if (lb != 0) return false;
                int rb = span.Slice(1).IndexOf(']');
                return rb >= 0;
            }

            private TeonArray ParseArrayBlock(string key, int childIndent)
            {
                // Current line (peeked) is the header (indented)
                string header = PeekNonEmptyLine()!;
                int indent = CountIndent(header);
                if (indent != childIndent) throw Error("Array header must be indented one level.", header, indent + 1);
                ConsumeLine();

                var (_, length, schema, delim) = ParseArrayHeader(header.AsSpan(indent));
                var arr = new TeonArray(length ?? 0) { Schema = schema };
                var delimiter = delim ?? _delimiter;

                if (schema is not null)
                {
                    // Rows until dedent or until 'length' lines consumed (if length != null)
                    ParseUniformRowsIntoArray(arr, childIndent, length, schema, delimiter);
                }
                else
                {
                    // Block list
                    ParseArrayBlockListIntoArray(arr, childIndent, length, delimiter);
                }
                return arr;
            }

            private async Task ParseArrayBlockAsync(ITeonVisitor visitor, string key, int childIndent, CancellationToken cancel)
            {
                string header = PeekNonEmptyLine()!;
                int indent = CountIndent(header);
                if (indent != childIndent) throw Error("Array header must be indented one level.", header, indent + 1);
                ConsumeLine();

                var (_, length, schema, delim) = ParseArrayHeader(header.AsSpan(indent));
                var delimiter = delim ?? _delimiter;

                visitor.OnArrayStart(key, length, schema);

                if (schema is not null)
                {
                    await ParseUniformRowsToVisitor(visitor, childIndent, length, schema, delimiter, cancel).ConfigureAwait(false);
                }
                else
                {
                    await ParseArrayBlockListToVisitor(visitor, childIndent, length, delimiter, cancel).ConfigureAwait(false);
                }

                visitor.OnArrayEnd();
            }

            private TeonArray ParseArrayAfterHeader(ReadOnlySpan<char> rest, string line, int restStart, int baseIndent)
            {
                var (lenKey, length, schema, delim) = ParseArrayHeader(rest);
                var arr = new TeonArray(length ?? 0) { Schema = schema };
                var delimiter = delim ?? _delimiter;

                if (schema is not null)
                {
                    // Expect new line with rows at indent+1
                    string? next = PeekNonEmptyLine();
                    if (next is null || CountIndent(next) <= baseIndent)
                        throw Error("Expected indented uniform rows.", next ?? "", 1);
                    ParseUniformRowsIntoArray(arr, baseIndent + _opt.IndentSize, length, schema, delimiter);
                }
                else
                {
                    // Inline values: value (delim value)* on same line
                    var tailIdx = rest.IndexOf(':');
                    if (tailIdx < 0) throw new FormatException("Inline array requires ':' then values.");
                    var values = rest.Slice(tailIdx + 1);
                    int valuesStart = restStart + tailIdx + 1;
                    int valuesLeading = CountLeadingWhitespace(values);
                    values = values.Slice(Math.Min(valuesLeading, values.Length));
                    valuesStart += valuesLeading;
                    if (values.Length == 0)
                    {
                        // Or block list
                        string? look = PeekNonEmptyLine();
                        if (look is null || CountIndent(look) <= baseIndent)
                            return arr;
                        ParseArrayBlockListIntoArray(arr, baseIndent + _opt.IndentSize, length, delimiter);
                    }
                    else
                    {
                        Span<Range> slices = _opt.MaxColumns <= 64 ? stackalloc Range[64] : default;
                        Range[]? rented = null;
                        if (_opt.MaxColumns <= 64)
                        {
                            slices = slices.Slice(0, _opt.MaxColumns);
                        }
                        else
                        {
                            rented = ArrayPool<Range>.Shared.Rent(_opt.MaxColumns);
                            slices = rented.AsSpan(0, _opt.MaxColumns);
                        }

                        try
                        {
                            bool needsUnescape;
                            int n = SplitRowIntoRanges(values, delimiter, slices, out needsUnescape);
                            if (length is not null && n != length.Value)
                                throw new FormatException($"Inline array length mismatch: declared {length} got {n}");
                            int rowLen = values.Length;
                            for (int i = 0; i < n; i++)
                            {
                                var field = values[slices[i]];
                                int relStart = slices[i].Start.GetOffset(rowLen);
                                arr.Add(ParseScalarField(field, needsUnescape, line, valuesStart + relStart));
                            }
                        }
                        finally
                        {
                            if (rented is not null)
                                ArrayPool<Range>.Shared.Return(rented);
                        }
                    }
                }
                return arr;
            }

            private (string? key, int? length, string[]? schema, char? delimiter) ParseArrayHeader(ReadOnlySpan<char> span)
            {
                // Formats:
                // [N]{a,b,c}:
                // [N]:
                // {schema} only is NOT allowed (must have [N])
                // length may be '*' (unknown) -> parsed as null
                int idx = 0;
                if (span[idx] != '[') throw new FormatException("Array header must begin with '['.");
                idx++;
                int end = span.Slice(idx).IndexOf(']');
                if (end < 0) throw new FormatException("Unterminated array length.");
                var lenSpan = span.Slice(idx, end);
                idx += end + 1;
                int? length = null;
                var lenStr = lenSpan.Trim().ToString();
                if (lenStr != "*" && lenStr.Length > 0)
                {
                    if (!int.TryParse(lenStr, NumberStyles.None, CultureInfo.InvariantCulture, out int L) || L < 0)
                        throw new FormatException("Invalid array length.");
                    length = L;
                }

                string[]? schema = null;
                char? delimiter = null;

                var after = span.Slice(idx).TrimStart();
                if (after.Length > 0 && after[0] == '{')
                {
                    int rb = after.Slice(1).IndexOf('}');
                    if (rb < 0) throw new FormatException("Unterminated schema header.");
                    var header = after.Slice(1, rb);
                    var (cols, delim) = ParseSchemaHeader(header);
                    schema = cols;
                    delimiter = delim;
                    after = after.Slice(rb + 2).TrimStart();
                }

                if (after.Length == 0 || after[0] != ':') throw new FormatException("Expected ':' after array header.");
                return (null, length, schema, delimiter);
            }

            private (string[] columns, char delimiter) ParseSchemaHeader(ReadOnlySpan<char> header)
            {
                // autodetect delimiter among ',', '|', '\t'
                char delim = DetectDelimiter(header);
                var cols = header.ToString().Split(delim, StringSplitOptions.None | StringSplitOptions.TrimEntries);
                if (cols.Length == 0) throw new FormatException("Empty schema.");
                if (cols.Length > _opt.MaxColumns) throw new FormatException("Too many schema columns.");
                return (cols, delim);
            }

            private char DetectDelimiter(ReadOnlySpan<char> s)
            {
                int commas = 0, pipes = 0, tabs = 0;
                foreach (char c in s)
                {
                    if (c == ',') commas++;
                    else if (c == '|') pipes++;
                    else if (c == '\t') tabs++;
                }
                if (pipes > commas && pipes >= tabs) return '|';
                if (tabs > commas && tabs > pipes) return '\t';
                return ','; // default
            }

            private void ParseUniformRowsSequential(TeonArray arr, int rowIndent, int? length, string[] schema, char delimiter)
            {
                int count = 0;
                Span<Range> slices = stackalloc Range[_opt.MaxColumns];
                while (true)
                {
                    string? line = PeekNonEmptyLine();
                    if (line is null) break;

                    int ind = CountIndent(line);
                    if (ind < rowIndent) break;
                    if (ind != rowIndent) throw Error("Uniform row must match array row indentation.", line, ind + 1);
                    ConsumeLine();
                    if (_opt.AllowComments && IsCommentOrBlank(line)) continue;

                    var rowSpan = line.AsSpan(ind);
                    int rowLen = rowSpan.Length;
                    bool needsUnescape;
                    int n = TeonSimd.SplitRow(rowSpan, delimiter, slices, slices.Length, out needsUnescape);
                    if (n != schema.Length) throw new FormatException($"Row has {n} columns but schema has {schema.Length}.");

                    var obj = new TeonObject(schema.Length);
                    for (int c = 0; c < n; c++)
                    {
                        var range = slices[c];
                        var field = rowSpan[range];
                        int relStart = range.Start.GetOffset(rowLen);
                        int absoluteStart = ind + relStart;
                        obj.Add(schema[c], ParseScalarField(field, needsUnescape, line, absoluteStart));
                    }
                    arr.Add(obj);

                    if (length is not null && ++count == length.Value) break;
                }
            }

            private void ParseUniformRowsIntoArray(TeonArray arr, int rowIndent, int? length, string[] schema, char delimiter)
            {
                int initialCount = arr.Count;
                if (length is int known && (!_opt.ParallelRowParsing || known <= 64))
                {
                    ParseUniformRowsSequential(arr, rowIndent, length, schema, delimiter);
                    if (arr.Count - initialCount != known)
                        throw new FormatException($"Array length mismatch: expected {known}, got {arr.Count - initialCount}.");
                    return;
                }

                var rows = new List<RowSlice>(length ?? 1024);
                int read = 0;
                while (true)
                {
                    string? line = PeekNonEmptyLine();
                    if (line is null) break;
                    int ind = CountIndent(line);
                    if (ind < rowIndent) break;
                    if (ind != rowIndent) throw Error("Uniform row must match array row indentation.", line, ind + 1);
                    ConsumeLine();
                    if (_opt.AllowComments && IsCommentOrBlank(line)) continue;

                    rows.Add(new RowSlice(line, ind, line.Length - ind));
                    if (length is not null && ++read == length.Value) break;
                }

                int total = rows.Count;
                var results = new TeonObject[total];
                int maxDegree = _opt.ParallelRowParsing ? Math.Max(1, _opt.MaxDegreeOfParallelism) : 1;
                int chunk = Math.Min(Math.Max(256, total / (maxDegree * 4 + 1)), 4096);
                if (chunk <= 0) chunk = Math.Max(total, 1);
                var options = new ParallelOptions { MaxDegreeOfParallelism = maxDegree };

                for (int offset = 0; offset < total; offset += chunk)
                {
                    int take = Math.Min(chunk, total - offset);

                    System.Threading.Tasks.Parallel.For(
                        0,
                        take,
                        options,
                        i =>
                        {
                            int index = offset + i;
                            var row = rows[index];
                            var rowSpan = row.AsSpan();
                            int rowLen = rowSpan.Length;
                            Span<Range> slices = stackalloc Range[_opt.MaxColumns];
                            bool needsUnescape;
                            int n = TeonSimd.SplitRow(rowSpan, delimiter, slices, slices.Length, out needsUnescape);
                            if (n != schema.Length) throw new FormatException($"Row has {n} columns but schema has {schema.Length}.");

                            var obj = new TeonObject(schema.Length);
                            for (int c = 0; c < n; c++)
                            {
                                var range = slices[c];
                                var field = rowSpan[range];
                                int relStart = range.Start.GetOffset(rowLen);
                                int absoluteStart = row.Start + relStart;
                                obj.Add(schema[c], ParseScalarField(field, needsUnescape, row.Line, absoluteStart));
                            }
                            results[index] = obj;
                        });
                }

                for (int i = 0; i < results.Length; i++) arr.Add(results[i]);

                if (length is not null && results.Length != length.Value)
                    throw new FormatException($"Array length mismatch: expected {length.Value}, got {results.Length}.");
            }

            private Task ParseUniformRowsToVisitor(ITeonVisitor visitor, int rowIndent, int? length, string[] schema, char delimiter, CancellationToken cancel)
            {
                int batchSize = GetRowBatchSize();
                var batch = new List<RowSlice>(Math.Min(batchSize, 1024));
                int produced = 0;
                bool done = false;

                while (!done)
                {
                    batch.Clear();
                    while (batch.Count < batchSize)
                    {
                        cancel.ThrowIfCancellationRequested();
                        string? line = PeekNonEmptyLine();
                        if (line is null)
                        {
                            done = true;
                            break;
                        }

                        int ind = CountIndent(line);
                        if (ind < rowIndent)
                        {
                            done = true;
                            break;
                        }
                        if (ind != rowIndent)
                            throw Error("Uniform row must match array row indentation.", line, ind + 1);

                        ConsumeLine();
                        if (_opt.AllowComments && IsCommentOrBlank(line)) continue;

                        batch.Add(new RowSlice(line, ind, line.Length - ind));
                        produced++;
                        if (length is not null && produced == length.Value)
                        {
                            done = true;
                            break;
                        }
                    }

                    if (batch.Count > 0)
                    {
                        var parsed = ParseUniformRowBatch(batch, schema, delimiter);
                        for (int i = 0; i < parsed.Length; i++)
                            visitor.OnArrayItem(parsed[i]);
                    }

                    if (done)
                        break;
                }

                if (length is not null && produced != length.Value)
                    throw new FormatException($"Array length mismatch: expected {length}, got {produced}.");

                return Task.CompletedTask;
            }

            private int GetRowBatchSize()
            {
                int size = _opt.ParallelBatchSize;
                if (size <= 0) size = 1024;
                return size;
            }

            private static int CountLeadingWhitespace(ReadOnlySpan<char> span)
            {
                int i = 0;
                while (i < span.Length && char.IsWhiteSpace(span[i])) i++;
                return i;
            }

            private TeonObject[] ParseUniformRowBatch(List<RowSlice> batch, string[] schema, char delimiter)
            {
                if (batch.Count == 0) return Array.Empty<TeonObject>();
                var results = new TeonObject[batch.Count];

                if (_opt.ParallelRowParsing && batch.Count > 1)
                {
                    var options = new ParallelOptions { MaxDegreeOfParallelism = _opt.MaxDegreeOfParallelism };
                    System.Threading.Tasks.Parallel.For(0, batch.Count, options, i =>
                    {
                        results[i] = ParseUniformRow(batch[i], schema, delimiter);
                    });
                }
                else
                {
                    for (int i = 0; i < batch.Count; i++)
                        results[i] = ParseUniformRow(batch[i], schema, delimiter);
                }

                return results;
            }

            private TeonObject ParseUniformRow(RowSlice slice, string[] schema, char delimiter)
            {
                var span = slice.AsSpan();
                int rowLen = span.Length;
                Span<Range> slots = schema.Length <= 64 ? stackalloc Range[64] : default;
                Range[]? rented = null;

                if (schema.Length <= 64)
                {
                    slots = slots.Slice(0, schema.Length);
                }
                else
                {
                    rented = ArrayPool<Range>.Shared.Rent(schema.Length);
                    slots = rented.AsSpan(0, schema.Length);
                }

                try
                {
                    bool needsUnescape;
                    int found = SplitRowIntoRanges(span, delimiter, slots, out needsUnescape);
                    if (found != schema.Length)
                        throw new FormatException($"Row has {found} columns but schema has {schema.Length}.");

                    var obj = new TeonObject(schema.Length);
                    for (int i = 0; i < schema.Length; i++)
                    {
                        var range = slots[i];
                        var field = span[range];
                        int relStart = range.Start.GetOffset(rowLen);
                        int absoluteStart = slice.Start + relStart;
                        obj.Add(schema[i], ParseScalarField(field, needsUnescape, slice.Line, absoluteStart));
                    }
                    return obj;
                }
                finally
                {
                    if (rented is not null)
                        ArrayPool<Range>.Shared.Return(rented);
                }
            }

            private static int SplitRowIntoRanges(ReadOnlySpan<char> text, char delimiter, Span<Range> slots, out bool requiresUnescape)
                => TeonSimd.SplitRow(text, delimiter, slots, slots.Length, out requiresUnescape);

            private void ParseArrayBlockListIntoArray(TeonArray arr, int itemIndent, int? length, char delimiter)
            {
                int count = 0;
                while (true)
                {
                    string? line = PeekNonEmptyLine();
                    if (line is null) break;
                    int ind = CountIndent(line);
                    if (ind < itemIndent) break;
                    if (ind != itemIndent) throw Error("List item indentation mismatch.", line, ind + 1);
                    ConsumeLine();
                    if (_opt.AllowComments && IsCommentOrBlank(line)) continue;

                    var span = line.AsSpan(ind);
                    int valueAbsStart = ind;
                    if (!span.IsEmpty && span[0] == '-')
                    {
                        span = span.Slice(1);
                        valueAbsStart += 1;
                        int dashSkip = CountLeadingWhitespace(span);
                        span = span.Slice(dashSkip);
                        valueAbsStart += dashSkip;
                    }

                    if (span.Length == 0)
                    {
                        // nested element follows
                        string? look = PeekNonEmptyLine();
                        if (look is null || CountIndent(look) <= itemIndent) { arr.Add(TeonNull.Instance); continue; }

                        if (IsArrayHeader(look.AsSpan(CountIndent(look))))
                        {
                            var nested = ParseArrayBlock(null!, itemIndent + _opt.IndentSize);
                            arr.Add(nested);
                        }
                        else
                        {
                            var obj = new TeonObject();
                            ParseObjectBody(obj, itemIndent + _opt.IndentSize);
                            arr.Add(obj);
                        }
                    }
                    else
                    {
                        // scalar on same line (or inline array header)
                        if (IsArrayHeader(span))
                        {
                            var nested = ParseArrayAfterHeader(span, line, valueAbsStart, itemIndent);
                            arr.Add(nested);
                        }
                        else
                        {
                            arr.Add(ParseScalarInline(span, line, valueAbsStart));
                        }
                    }

                    count++;
                    if (length is not null && count == length.Value) break;
                }
            }

            private async Task ParseArrayBlockListToVisitor(ITeonVisitor visitor, int itemIndent, int? length, char delimiter, CancellationToken cancel)
            {
                int count = 0;
                while (true)
                {
                    cancel.ThrowIfCancellationRequested();
                    string? line = PeekNonEmptyLine();
                    if (line is null) break;
                    int ind = CountIndent(line);
                    if (ind < itemIndent) break;
                    if (ind != itemIndent) throw Error("List item indentation mismatch.", line, ind + 1);
                    ConsumeLine();
                    if (_opt.AllowComments && IsCommentOrBlank(line)) continue;

                    var span = line.AsSpan(ind);
                    int valueAbsStart = ind;
                    if (!span.IsEmpty && span[0] == '-')
                    {
                        span = span.Slice(1);
                        valueAbsStart += 1;
                        int dashSkip = CountLeadingWhitespace(span);
                        span = span.Slice(dashSkip);
                        valueAbsStart += dashSkip;
                    }

                    if (span.Length == 0)
                    {
                        string? look = PeekNonEmptyLine();
                        if (look is null || CountIndent(look) <= itemIndent) { visitor.OnArrayItem(TeonNull.Instance); continue; }

                        if (IsArrayHeader(look.AsSpan(CountIndent(look))))
                        {
                            var nested = ParseArrayBlock(null!, itemIndent + _opt.IndentSize);
                            visitor.OnArrayItem(nested);
                        }
                        else
                        {
                            visitor.OnObjectStart(null);
                            await ParseObjectBodyAsync(visitor, itemIndent + _opt.IndentSize, cancel).ConfigureAwait(false);
                            visitor.OnObjectEnd();
                        }
                    }
                    else
                    {
                        if (IsArrayHeader(span))
                        {
                            var nested = ParseArrayAfterHeader(span, line, valueAbsStart, itemIndent);
                            visitor.OnArrayItem(nested);
                        }
                        else
                        {
                            visitor.OnArrayItem(ParseScalarInline(span, line, valueAbsStart));
                        }
                    }

                    count++;
                    if (length is not null && count == length.Value) break;
                }
            }

            private TeonNode ParseScalarInline(ReadOnlySpan<char> span, string line, int absoluteStart)
            {
                if (span.Length == 0)
                    return new TeonString(line, absoluteStart, 0, maybeHasEscape: false);

                int leading = 0;
                while (leading < span.Length && char.IsWhiteSpace(span[leading])) leading++;
                int trailing = 0;
                while (trailing < span.Length - leading && char.IsWhiteSpace(span[span.Length - 1 - trailing])) trailing++;

                int coreLength = span.Length - leading - trailing;
                if (coreLength <= 0)
                    return new TeonString(line, absoluteStart + leading, 0, maybeHasEscape: false);

                var core = span.Slice(leading, coreLength);
                int absStart = absoluteStart + leading;

                if (core[0] == '"')
                {
                    if (core.Length < 2 || core[^1] != '"') throw Error("Unterminated string.", line, absStart + 1);
                    return new TeonString(line, absStart + 1, core.Length - 2, maybeHasEscape: true);
                }

                if (core.Length == 4 && core.Equals("null".AsSpan(), StringComparison.Ordinal)) return TeonNull.Instance;
                if (core.Length == 4 && core.Equals("true".AsSpan(), StringComparison.Ordinal)) return TeonBoolean.True;
                if (core.Length == 5 && core.Equals("false".AsSpan(), StringComparison.Ordinal)) return TeonBoolean.False;

                if (TryParseNumber(core, out TeonNumber? num)) return num!;

                return new TeonString(line, absStart, core.Length, maybeHasEscape: false);
            }

            private TeonNode ParseScalarField(ReadOnlySpan<char> field, bool quotedMayNeedUnescape, string? source = null, int sourceOffset = 0)
            {
                // Field came from row splitter: it *excludes* surrounding quotes for quoted fields.
                // We still need to detect number/bool/null vs string.
                var s = field;
                if (s.Length == 0)
                {
                    return source is not null
                        ? new TeonString(source, sourceOffset, 0, maybeHasEscape: false)
                        : new TeonString(string.Empty);
                }

                // literals
                if (s.Length == 4 && s.Equals("null".AsSpan(), StringComparison.Ordinal)) return TeonNull.Instance;
                if (s.Length == 4 && s.Equals("true".AsSpan(), StringComparison.Ordinal)) return TeonBoolean.True;
                if (s.Length == 5 && s.Equals("false".AsSpan(), StringComparison.Ordinal)) return TeonBoolean.False;

                if (TryParseNumber(s, out TeonNumber? num)) return num!;

                if (source is not null)
                {
                    bool maybeHasEscape = quotedMayNeedUnescape && s.IndexOf('\\') >= 0;
                    return new TeonString(source, sourceOffset, s.Length, maybeHasEscape);
                }

                string text = quotedMayNeedUnescape ? TeonSimd.JsonUnescape(s) : new string(s);
                return new TeonString(text);
            }

            private bool TryParseNumber(ReadOnlySpan<char> s, out TeonNumber? number)
            {
                number = null;
                // int?
                if (!s.IsEmpty && (char.IsDigit(s[0]) || s[0] == '-' || s[0] == '+'))
                {
                    // Heuristic: if contains '.' or 'e'/'E' -> double
                    if (s.IndexOf('.') >= 0 || s.IndexOf('e') >= 0 || s.IndexOf('E') >= 0)
                    {
                        if (double.TryParse(s, NumberStyles.Float, _opt.Culture, out var d))
                        {
                            number = new TeonNumber(d); return true;
                        }
                    }
                    else
                    {
                        if (long.TryParse(s, NumberStyles.Integer, _opt.Culture, out var l))
                        {
                            number = GetCachedInteger(l); return true;
                        }
                    }
                }
                return false;
            }

            private string ParseKey(ReadOnlySpan<char> key, string line, int col)
            {
                key = key.Trim();
                if (key.Length == 0) throw Error("Empty key.", line, col);
                if (key[0] == '"')
                {
                    if (key.Length < 2 || key[^1] != '"') throw Error("Unterminated quoted key.", line, col);
                    var inner = key.Slice(1, key.Length - 2);
                    var parsed = _opt.JsonEscapes ? TeonSimd.JsonUnescape(inner) : new string(inner);
                    return InternKey(parsed);
                }
                // validate no colon or control characters
                for (int i = 0; i < key.Length; i++)
                {
                    char c = key[i];
                    if (c == ':' || c == '\r' || c == '\n') throw Error("Illegal character in key.", line, col + i);
                }
                return InternKey(new string(key));
            }

            private string InternKey(string key)
            {
                if (key.Length <= 16)
                {
                    if (_keyIntern.TryGetValue(key, out var existing))
                        return existing;
                    _keyIntern[key] = key;
                }
                return key;
            }

            private static TeonNumber[] CreateSmallIntCache()
            {
                var size = SmallIntMax - SmallIntMin + 1;
                var cache = new TeonNumber[size];
                for (int i = 0; i < size; i++)
                    cache[i] = new TeonNumber(SmallIntMin + i);
                return cache;
            }

            private static TeonNumber GetCachedInteger(long value)
            {
                if (value >= SmallIntMin && value <= SmallIntMax)
                    return s_smallIntCache[value - SmallIntMin];
                return new TeonNumber(value);
            }

            // ---------- Reader helpers ----------
            private string? PeekNonEmptyLine()
            {
                if (_buffered is not null) return _buffered;
                string? line;
                while ((line = _reader.ReadLine()) is not null)
                {
                    _lineNo++;
                    if (_opt.AllowComments && IsCommentOrBlank(line)) continue;
                    _buffered = line;
                    return line;
                }
                return null;
            }

            private void ConsumeLine() => _buffered = null;

            private bool IsCommentOrBlank(string line)
            {
                var s = line.AsSpan().TrimStart();
                return s.Length == 0 || (s[0] == '#');
            }

            private int CountIndent(string line)
            {
                int i = 0, spaces = 0;
                for (; i < line.Length; i++)
                {
                    char c = line[i];
                    if (c == ' ') spaces++;
                    else if (c == '\t')
                    {
                        if (_opt.DisallowTabIndent) throw Error("Tabs are not allowed in indentation.", line, i + 1);
                        spaces += 4; // treat tab as 4 spaces if tabs allowed
                    }
                    else break;
                }
                // normalize to configured indent size
                if (spaces % _opt.IndentSize != 0)
                    throw Error($"Indentation must be a multiple of {_opt.IndentSize}.", line, i + 1);
                return spaces;
            }

            private TeonParseException Error(string message, string line, int column)
                => new TeonParseException(message, _lineNo, column);
        }
    }
}
