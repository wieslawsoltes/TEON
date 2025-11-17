// TeonOptions.cs
using System;
using System.Globalization;

namespace Teon
{
    public sealed record TeonOptions
    {
        /// <summary>Indent size in spaces. All blocks must change indent in multiples of this value.</summary>
        public int IndentSize { get; init; } = 2;

        /// <summary>Allow lines starting with '#' (after indentation) as comments.</summary>
        public bool AllowComments { get; init; } = true;

        /// <summary>Default delimiter for inline lists and uniform rows (',' by default). May be overridden by schema header.</summary>
        public char DefaultDelimiter { get; init; } = ',';

        /// <summary>Allow a first-line directive: !teon v=1 indent=2 delim=,</summary>
        public bool AllowDirectives { get; init; } = true;

        /// <summary>Disallow tabs in indentation (recommended); tabs inside quoted strings are permitted.</summary>
        public bool DisallowTabIndent { get; init; } = true;

        /// <summary>Maximum nesting depth to protect against malicious inputs.</summary>
        public int MaxDepth { get; init; } = 256;

        /// <summary>Maximum number of columns in a uniform row.</summary>
        public int MaxColumns { get; init; } = 2048;

        /// <summary>Maximum row length in characters.</summary>
        public int MaxRowChars { get; init; } = 1_000_000;

        /// <summary>Enable SIMD accelerated scanning if hardware supports it.</summary>
        public bool UseSimd { get; init; } = true;

        /// <summary>Enable multithreaded parsing of uniform array rows (chunked + ordered).</summary>
        public bool ParallelRowParsing { get; init; } = true;

        /// <summary>Max degree of parallelism for row parsing.</summary>
        public int MaxDegreeOfParallelism { get; init; } = Math.Max(1, Environment.ProcessorCount);

        /// <summary>Maximum number of uniform rows parsed per batch before emitting results.</summary>
        public int ParallelBatchSize { get; init; } = 8192;

        /// <summary>Culture for number parsing (Invariant recommended).</summary>
        public CultureInfo Culture { get; init; } = CultureInfo.InvariantCulture;

        /// <summary>JSON-like quoting inside strings (\" \\ \n \t \r \b \f \uXXXX).</summary>
        public bool JsonEscapes { get; init; } = true;

        public static TeonOptions Default { get; } = new TeonOptions();
    }
}
