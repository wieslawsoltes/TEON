// TeonWriter.cs
using System;
using System.Buffers;
using System.Buffers.Text;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Tasks;

namespace Teon
{
    public static class TeonWriter
    {
        public static async Task WriteAsync(TeonNode node, Stream utf8Stream, TeonOptions? options = null)
        {
            ArgumentNullException.ThrowIfNull(node);
            ArgumentNullException.ThrowIfNull(utf8Stream);
            options ??= TeonOptions.Default;

            await using var bufferWriter = new StreamBufferWriter(utf8Stream);
            var writer = new Utf8TeonWriter(bufferWriter, options);
            writer.Write(node, indent: 0);
            await bufferWriter.FlushAsync().ConfigureAwait(false);
        }

        public static async Task WriteAsync(TeonNode node, TextWriter writer, TeonOptions? options = null)
        {
            ArgumentNullException.ThrowIfNull(node);
            ArgumentNullException.ThrowIfNull(writer);
            options ??= TeonOptions.Default;

            if (writer is StreamWriter streamWriter)
            {
                await WriteAsync(node, streamWriter.BaseStream, options).ConfigureAwait(false);
                await streamWriter.FlushAsync().ConfigureAwait(false);
                return;
            }

            var buffer = new ArrayBufferWriter<byte>(4096);
            var utf8Writer = new Utf8TeonWriter(buffer, options);
            utf8Writer.Write(node, indent: 0);
            var text = Encoding.UTF8.GetString(buffer.WrittenSpan);
            await writer.WriteAsync(text).ConfigureAwait(false);
        }

        public static void Write(TeonNode node, IBufferWriter<byte> destination, TeonOptions? options = null)
        {
            ArgumentNullException.ThrowIfNull(node);
            ArgumentNullException.ThrowIfNull(destination);
            options ??= TeonOptions.Default;
            var writer = new Utf8TeonWriter(destination, options);
            writer.Write(node, indent: 0);
        }
    }

    file sealed class Utf8TeonWriter
    {
        private readonly IBufferWriter<byte> _dst;
        private readonly TeonOptions _opt;

        private static readonly Encoding Utf8 = new UTF8Encoding(false);

        private static ReadOnlySpan<byte> NL => "\n"u8;
        private static ReadOnlySpan<byte> COLON => ":"u8;
        private static ReadOnlySpan<byte> COLON_SPACE => ": "u8;
        private static ReadOnlySpan<byte> DASH_SPACE => "- "u8;
        private static ReadOnlySpan<byte> TRUE => "true"u8;
        private static ReadOnlySpan<byte> FALSE => "false"u8;
        private static ReadOnlySpan<byte> NULL => "null"u8;

        public Utf8TeonWriter(IBufferWriter<byte> destination, TeonOptions options)
        {
            _dst = destination;
            _opt = options;
        }

        public void Write(TeonNode node, int indent)
        {
            switch (node.Type)
            {
                case TeonNodeType.Object:
                    WriteObject((TeonObject)node, indent);
                    break;
                case TeonNodeType.Array:
                    WriteArray((TeonArray)node, indent);
                    break;
                default:
                    WriteScalar(node);
                    WriteNl();
                    break;
            }
        }

        private void WriteObject(TeonObject obj, int indent)
        {
            foreach (var (key, value) in obj)
            {
                WriteIndent(indent);
                WriteIdentifier(key.AsSpan());

                switch (value)
                {
                    case TeonObject child:
                        WriteBytes(COLON);
                        WriteNl();
                        WriteObject(child, indent + _opt.IndentSize);
                        break;

                    case TeonArray array when array.Schema is not null:
                        WriteBytes(COLON_SPACE);
                        WriteUniformArray(array, indent + _opt.IndentSize, indent + _opt.IndentSize, inlineHeader: true);
                        break;

                    case TeonArray array when CanInlineArray(array):
                        WriteBytes(COLON_SPACE);
                        WriteInlineArray(array);
                        WriteNl();
                        break;

                    case TeonArray array:
                        WriteBytes(COLON);
                        WriteNl();
                        WriteArrayBlock(array, indent + _opt.IndentSize);
                        break;

                    default:
                        WriteBytes(COLON_SPACE);
                        WriteScalar(value);
                        WriteNl();
                        break;
                }
            }
        }

        private void WriteArray(TeonArray array, int indent)
        {
            if (array.Schema is not null)
            {
                WriteUniformArray(array, indent, indent + _opt.IndentSize, inlineHeader: false);
                return;
            }

            if (CanInlineArray(array))
            {
                WriteInlineArray(array);
                WriteNl();
                return;
            }

            WriteArrayBlock(array, indent);
        }

        private void WriteArrayBlock(TeonArray array, int indent)
        {
            foreach (var item in array)
            {
                WriteIndent(indent);
                WriteBytes(DASH_SPACE);

                switch (item)
                {
                    case TeonObject childObj:
                        WriteNl();
                        WriteObject(childObj, indent + _opt.IndentSize);
                        break;

                    case TeonArray childArray when childArray.Schema is not null:
                        WriteNl();
                        WriteUniformArray(childArray, indent + _opt.IndentSize, indent + _opt.IndentSize, inlineHeader: false);
                        break;

                    case TeonArray childArray when CanInlineArray(childArray):
                        WriteInlineArray(childArray);
                        WriteNl();
                        break;

                    case TeonArray childArray:
                        WriteNl();
                        WriteArrayBlock(childArray, indent + _opt.IndentSize);
                        break;

                    default:
                        WriteScalar(item);
                        WriteNl();
                        break;
                }
            }
        }

        private void WriteUniformArray(TeonArray array, int headerIndent, int rowIndent, bool inlineHeader)
        {
            var schema = array.Schema ?? throw new InvalidOperationException("Uniform array is missing schema.");
            char delimiter = _opt.DefaultDelimiter;

            if (!inlineHeader)
                WriteIndent(headerIndent);

            WriteByte((byte)'[');
            WriteInt(array.Count);
            WriteByte((byte)']');
            WriteByte((byte)'{');
            for (int i = 0; i < schema.Length; i++)
            {
                if (i > 0) WriteByte((byte)delimiter);
                WriteIdentifier(schema[i].AsSpan());
            }
            WriteUtf8("}:"u8);
            WriteNl();

            foreach (var item in array)
            {
                if (item is not TeonObject row)
                    throw new InvalidOperationException("Uniform row must be an object.");

                WriteIndent(rowIndent);
                for (int i = 0; i < schema.Length; i++)
                {
                    if (i > 0) WriteByte((byte)delimiter);
                    if (!row.TryGetValue(schema[i], out var field))
                        throw new InvalidOperationException($"Row missing '{schema[i]}' column.");
                    WriteFieldScalar(field);
                }
                WriteNl();
            }
        }

        private void WriteInlineArray(TeonArray array)
        {
            WriteByte((byte)'[');
            WriteInt(array.Count);
            WriteUtf8("]: "u8);
            for (int i = 0; i < array.Count; i++)
            {
                if (i > 0) WriteByte((byte)_opt.DefaultDelimiter);
                WriteFieldScalar(array[i]);
            }
        }

        private static bool CanInlineArray(TeonArray array)
        {
            if (array.Count > 8) return false;
            for (int i = 0; i < array.Count; i++)
            {
                var type = array[i].Type;
                if (type is not (TeonNodeType.String or TeonNodeType.Number or TeonNodeType.Boolean or TeonNodeType.Null))
                    return false;
            }
            return true;
        }

        private void WriteScalar(TeonNode node)
        {
            switch (node.Type)
            {
                case TeonNodeType.String:
                    WriteMaybeQuotedString(((TeonString)node).Value.AsSpan());
                    break;
                case TeonNodeType.Number:
                    var number = (TeonNumber)node;
                    if (number.IsInteger) WriteInt(number.Int64);
                    else WriteDouble(number.Double);
                    break;
                case TeonNodeType.Boolean:
                    WriteBytes(((TeonBoolean)node).Value ? TRUE : FALSE);
                    break;
                case TeonNodeType.Null:
                    WriteBytes(NULL);
                    break;
                default:
                    throw new InvalidOperationException($"Unsupported scalar node: {node.Type}");
            }
        }

        private void WriteFieldScalar(TeonNode node)
        {
            switch (node.Type)
            {
                case TeonNodeType.String:
                    WriteMaybeQuotedString(((TeonString)node).Value.AsSpan());
                    break;
                case TeonNodeType.Number:
                    var number = (TeonNumber)node;
                    if (number.IsInteger) WriteInt(number.Int64);
                    else WriteDouble(number.Double);
                    break;
                case TeonNodeType.Boolean:
                    WriteBytes(((TeonBoolean)node).Value ? TRUE : FALSE);
                    break;
                case TeonNodeType.Null:
                    WriteBytes(NULL);
                    break;
                default:
                    WriteUtf8("\"[complex]\""u8);
                    break;
            }
        }

        private void WriteIdentifier(ReadOnlySpan<char> text)
        {
            WriteMaybeQuotedString(text);
        }

        private void WriteMaybeQuotedString(ReadOnlySpan<char> text)
        {
            if (!NeedsQuotes(text))
            {
                WriteUtf8(text);
                return;
            }

            WriteByte((byte)'"');
            Span<byte> unicodeBuffer = stackalloc byte[6];
            int runStart = 0;
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                bool escape = c switch
                {
                    '"' or '\\' or '\n' or '\r' or '\t' or '\b' or '\f' => true,
                    _ when c < 0x20 => true,
                    _ => false
                };

                if (!escape) continue;

                if (i > runStart)
                    WriteUtf8(text.Slice(runStart, i - runStart));

                switch (c)
                {
                    case '"': WriteUtf8("\\\""u8); break;
                    case '\\': WriteUtf8("\\\\"u8); break;
                    case '\n': WriteUtf8("\\n"u8); break;
                    case '\r': WriteUtf8("\\r"u8); break;
                    case '\t': WriteUtf8("\\t"u8); break;
                    case '\b': WriteUtf8("\\b"u8); break;
                    case '\f': WriteUtf8("\\f"u8); break;
                    default:
                        unicodeBuffer[0] = (byte)'\\';
                        unicodeBuffer[1] = (byte)'u';
                        WriteHex((byte)((c >> 12) & 0xF), unicodeBuffer, 2);
                        WriteHex((byte)((c >> 8) & 0xF), unicodeBuffer, 3);
                        WriteHex((byte)((c >> 4) & 0xF), unicodeBuffer, 4);
                        WriteHex((byte)(c & 0xF), unicodeBuffer, 5);
                        WriteBytes(unicodeBuffer);
                        break;
                }

                runStart = i + 1;
            }

            if (runStart < text.Length)
                WriteUtf8(text.Slice(runStart));

            WriteByte((byte)'"');
        }

        private static void WriteHex(byte value, Span<byte> buffer, int index)
        {
            buffer[index] = (byte)(value < 10 ? '0' + value : 'A' + (value - 10));
        }

        private static bool NeedsQuotes(ReadOnlySpan<char> text)
        {
            if (text.Length == 0) return true;
            if (char.IsWhiteSpace(text[0]) || char.IsWhiteSpace(text[^1])) return true;
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (c is ':' or ',' or '|' or '\t' or '\n' or '\r' or '"' or '#' or '\\')
                    return true;
            }
            return false;
        }

        private void WriteIndent(int count)
        {
            if (count <= 0) return;
            var span = _dst.GetSpan(count);
            span.Slice(0, count).Fill((byte)' ');
            _dst.Advance(count);
        }

        private void WriteInt(long value)
        {
            Span<byte> buffer = stackalloc byte[20];
            if (!Utf8Formatter.TryFormat(value, buffer, out int written))
                throw new InvalidOperationException("Failed to format integer.");
            WriteBytes(buffer.Slice(0, written));
        }

        private void WriteDouble(double value)
        {
            Span<byte> buffer = stackalloc byte[32];
            if (!Utf8Formatter.TryFormat(value, buffer, out int written, new StandardFormat('G')))
                throw new InvalidOperationException("Failed to format double.");
            WriteBytes(buffer.Slice(0, written));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void WriteUtf8(ReadOnlySpan<char> text)
        {
            if (text.IsEmpty) return;
            int byteCount = Utf8.GetByteCount(text);
            Span<byte> span = _dst.GetSpan(byteCount);
            int written = Utf8.GetBytes(text, span);
            _dst.Advance(written);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void WriteUtf8(ReadOnlySpan<byte> ascii)
        {
            if (ascii.IsEmpty) return;
            var span = _dst.GetSpan(ascii.Length);
            ascii.CopyTo(span);
            _dst.Advance(ascii.Length);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void WriteBytes(ReadOnlySpan<byte> bytes)
        {
            if (bytes.IsEmpty) return;
            var span = _dst.GetSpan(bytes.Length);
            bytes.CopyTo(span);
            _dst.Advance(bytes.Length);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void WriteByte(byte value)
        {
            var span = _dst.GetSpan(1);
            span[0] = value;
            _dst.Advance(1);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void WriteNl() => WriteBytes(NL);
    }

    file sealed class StreamBufferWriter : IBufferWriter<byte>, IAsyncDisposable, IDisposable
    {
        private readonly Stream _stream;
        private byte[] _buffer;
        private int _index;
        private bool _disposed;

        public StreamBufferWriter(Stream stream, int initialSize = 8192)
        {
            _stream = stream;
            _buffer = ArrayPool<byte>.Shared.Rent(initialSize);
        }

        public void Advance(int count)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(StreamBufferWriter));
            _index += count;
        }

        public Memory<byte> GetMemory(int sizeHint = 0)
        {
            Ensure(sizeHint);
            return _buffer.AsMemory(_index);
        }

        public Span<byte> GetSpan(int sizeHint = 0)
        {
            Ensure(sizeHint);
            return _buffer.AsSpan(_index);
        }

        public void Flush()
        {
            if (_disposed) throw new ObjectDisposedException(nameof(StreamBufferWriter));
            FlushInternal();
        }

        public async ValueTask FlushAsync()
        {
            if (_disposed) throw new ObjectDisposedException(nameof(StreamBufferWriter));
            if (_index == 0) return;
            await _stream.WriteAsync(_buffer.AsMemory(0, _index)).ConfigureAwait(false);
            _index = 0;
        }

        public void Dispose()
        {
            if (_disposed) return;
            FlushInternal();
            ArrayPool<byte>.Shared.Return(_buffer);
            _buffer = Array.Empty<byte>();
            _disposed = true;
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }

        private void Ensure(int sizeHint)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(StreamBufferWriter));
            if (sizeHint <= 0) sizeHint = 256;
            int available = _buffer.Length - _index;
            if (available >= sizeHint) return;

            FlushInternal();
            if (_buffer.Length < sizeHint)
            {
                ArrayPool<byte>.Shared.Return(_buffer);
                _buffer = ArrayPool<byte>.Shared.Rent(sizeHint);
            }
        }

        private void FlushInternal()
        {
            if (_index == 0) return;
            _stream.Write(_buffer, 0, _index);
            _index = 0;
        }
    }
}
