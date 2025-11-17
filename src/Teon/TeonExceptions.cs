// TeonExceptions.cs
using System;

namespace Teon
{
    public sealed class TeonParseException : Exception
    {
        public int Line { get; }
        public int Column { get; }
        public string? Path { get; }

        public TeonParseException(string message, int line, int column, string? path = null, Exception? inner = null)
            : base($"{message} (line {line}, col {column}" + (path is null ? ")" : $", path: {path})"), inner)
        { Line = line; Column = column; Path = path; }
    }
}
