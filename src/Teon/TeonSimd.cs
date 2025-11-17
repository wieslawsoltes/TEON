// TeonSimd.cs
using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Teon
{
    internal static class TeonSimd
    {
        // SIMD-aware IndexOfAny for two chars (delimiter/quote, colon/space, etc.)
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static int IndexOfAny2(ReadOnlySpan<char> span, char a, char b)
        {
            // Fast path using built-in intrinsics if available
            int idx = span.IndexOfAny(a, b);
            return idx;

            // Note: .NET's IndexOfAny is already vectorized on modern runtimes. The separate
            // Vector<T> implementation is intentionally omitted to avoid duplication and JIT size.
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static int IndexOfChar(ReadOnlySpan<char> span, char ch) => span.IndexOf(ch);

        // Split a CSV-like row with JSON-style quoted fields and backslash escapes.
        // Returns number of fields written to 'slices'. Quotes are not included; escapes are not unescaped.
        internal static int SplitRow(ReadOnlySpan<char> line, char delimiter, Span<Range> slices, int maxCols, out bool requiresUnescape)
        {
            requiresUnescape = false;
            int count = 0;
            int i = 0;

            if (line.Length == 0)
            {
                slices[count++] = new Range(0, 0);
                return count;
            }

            while (i < line.Length)
            {
                if (count >= maxCols) throw new FormatException("Too many columns in row.");

                if (line[i] == '"')
                {
                    int start = i + 1;
                    i++;
                    while (i < line.Length)
                    {
                        int qi = IndexOfChar(line.Slice(i), '"');
                        if (qi < 0) throw new FormatException("Unterminated quoted field.");
                        qi += i;
                        if (qi > start && line[qi - 1] == '\\')
                        {
                            requiresUnescape = true;
                            i = qi + 1;
                            continue;
                        }

                        int end = qi;
                        i = qi + 1;
                        while (i < line.Length && line[i] == ' ') i++;
                        if (i < line.Length)
                        {
                            if (line[i] != delimiter) throw new FormatException("Expected delimiter after closing quote.");
                            i++;
                        }
                        slices[count++] = new Range(start, end);
                        goto nextField;
                    }

                    throw new FormatException("Unterminated quoted field.");
                }
                else
                {
                    int start = i;
                    while (i < line.Length && line[i] != delimiter) i++;
                    int end = i;
                    while (start < end && line[start] == ' ') start++;
                    while (end > start && line[end - 1] == ' ') end--;
                    slices[count++] = new Range(start, end);
                    if (i < line.Length && line[i] == delimiter)
                    {
                        i++;
                    }
                }

            nextField:
                ;
            }

            if (line.Length > 0 && line[^1] == delimiter)
            {
                if (count >= maxCols) throw new FormatException("Too many columns in row.");
                slices[count++] = new Range(line.Length, line.Length);
            }

            return count;
        }

        // JSON unescape in-place into a new string
        internal static string JsonUnescape(ReadOnlySpan<char> s)
        {
            // Fast path: nothing to unescape
            if (s.IndexOf('\\') < 0) return new string(s);
            Span<char> tmp = s.Length <= 1024 ? stackalloc char[s.Length] : new char[s.Length];
            int w = 0;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c != '\\') { tmp[w++] = c; continue; }
                if (++i >= s.Length) throw new FormatException("Bad escape");
                c = s[i];
                switch (c)
                {
                    case '"': tmp[w++] = '"'; break;
                    case '\\': tmp[w++] = '\\'; break;
                    case 'n': tmp[w++] = '\n'; break;
                    case 'r': tmp[w++] = '\r'; break;
                    case 't': tmp[w++] = '\t'; break;
                    case 'b': tmp[w++] = '\b'; break;
                    case 'f': tmp[w++] = '\f'; break;
                    case 'u':
                        if (i + 4 >= s.Length) throw new FormatException("Bad \\u escape");
                        ushort code = ParseHex16(s.Slice(i + 1, 4));
                        i += 4;
                        tmp[w++] = (char)code;
                        break;
                    default: throw new FormatException($"Unsupported escape \\{c}");
                }
            }
            return new string(tmp.Slice(0, w));

            static ushort ParseHex16(ReadOnlySpan<char> hex)
            {
                int v = 0;
                for (int i = 0; i < 4; i++)
                {
                    int d = hex[i] switch
                    {
                        >= '0' and <= '9' => hex[i] - '0',
                        >= 'a' and <= 'f' => hex[i] - 'a' + 10,
                        >= 'A' and <= 'F' => hex[i] - 'A' + 10,
                        _ => -1
                    };
                    if (d < 0) throw new FormatException("Bad hex digit");
                    v = (v << 4) | d;
                }
                return (ushort)v;
            }
        }
    }
}
