// TeonAst.cs
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;

namespace Teon
{
    public enum TeonNodeType { Object, Array, String, Number, Boolean, Null }

    public abstract class TeonNode
    {
        public abstract TeonNodeType Type { get; }
    }

    public sealed class TeonObject : TeonNode, IEnumerable<KeyValuePair<string, TeonNode>>
    {
        // Preserve insertion order
        private readonly List<KeyValuePair<string, TeonNode>> _pairs;

        public TeonObject(int capacity = 0)
            => _pairs = capacity > 0 ? new List<KeyValuePair<string, TeonNode>>(capacity) : new List<KeyValuePair<string, TeonNode>>();

        public override TeonNodeType Type => TeonNodeType.Object;
        public int Count => _pairs.Count;

        public TeonNode this[string key]
        {
            get
            {
                for (int i = 0; i < _pairs.Count; i++)
                    if (_pairs[i].Key == key) return _pairs[i].Value;
                throw new KeyNotFoundException(key);
            }
            set => AddOrReplace(key, value);
        }

        public void Add(string key, TeonNode value) => _pairs.Add(new KeyValuePair<string, TeonNode>(key, value));

        public void AddOrReplace(string key, TeonNode value)
        {
            for (int i = 0; i < _pairs.Count; i++)
            {
                if (_pairs[i].Key == key) { _pairs[i] = new KeyValuePair<string, TeonNode>(key, value); return; }
            }
            _pairs.Add(new KeyValuePair<string, TeonNode>(key, value));
        }

        public bool TryGetValue(string key, [NotNullWhen(true)] out TeonNode? value)
        {
            for (int i = 0; i < _pairs.Count; i++)
                if (_pairs[i].Key == key) { value = _pairs[i].Value; return true; }
            value = null; return false;
        }

        public IEnumerator<KeyValuePair<string, TeonNode>> GetEnumerator() => _pairs.GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    public sealed class TeonArray : TeonNode, IEnumerable<TeonNode>
    {
        private readonly List<TeonNode> _items;
        public override TeonNodeType Type => TeonNodeType.Array;
        public int Count => _items.Count;
        public string[]? Schema { get; internal set; } // only for uniform arrays

        public TeonArray(int capacity = 0)
            => _items = capacity > 0 ? new List<TeonNode>(capacity) : new List<TeonNode>();

        public void Add(TeonNode node) => _items.Add(node);
        public TeonNode this[int index] { get => _items[index]; set => _items[index] = value; }
        public IEnumerator<TeonNode> GetEnumerator() => _items.GetEnumerator();
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    public sealed class TeonString : TeonNode
    {
        public override TeonNodeType Type => TeonNodeType.String;

        private readonly string? _source;
        private readonly int _start;
        private readonly int _length;
        private readonly bool _isSlice;
        private readonly bool _maybeHasEscape;
        private string? _value;

        public TeonString(string value)
        {
            _value = value ?? string.Empty;
            _source = null;
            _start = 0;
            _length = 0;
            _isSlice = false;
            _maybeHasEscape = false;
        }

        internal TeonString(string source, int start, int length, bool maybeHasEscape)
        {
            _source = source;
            _start = start;
            _length = length;
            _isSlice = true;
            _maybeHasEscape = maybeHasEscape;
        }

        public string Value
        {
            get
            {
                if (_value is not null) return _value;
                if (!_isSlice) return _value = string.Empty;

                if (_length == 0)
                    return _value = string.Empty;

                var span = _source!.AsSpan(_start, _length);
                if (_maybeHasEscape && span.IndexOf('\\') >= 0)
                {
                    _value = TeonSimd.JsonUnescape(span);
                }
                else
                {
                    _value = new string(span);
                }
                return _value;
            }
        }

        public override string ToString() => Value;
    }

    public sealed class TeonNumber : TeonNode
    {
        public override TeonNodeType Type => TeonNodeType.Number;
        public bool IsInteger { get; }
        public long Int64 { get; }
        public double Double { get; }

        public TeonNumber(long value) { IsInteger = true; Int64 = value; Double = value; }
        public TeonNumber(double value) { IsInteger = false; Double = value; Int64 = (long)value; }

        public override string ToString() => IsInteger ? Int64.ToString() : Double.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
    }

    public sealed class TeonBoolean : TeonNode
    {
        public static readonly TeonBoolean True = new(true);
        public static readonly TeonBoolean False = new(false);

        public override TeonNodeType Type => TeonNodeType.Boolean;
        public bool Value { get; }

        private TeonBoolean(bool value) => Value = value;

        public override string ToString() => Value ? "true" : "false";
    }

    public sealed class TeonNull : TeonNode
    {
        public static readonly TeonNull Instance = new();
        private TeonNull() { }
        public override TeonNodeType Type => TeonNodeType.Null;
        public override string ToString() => "null";
    }
}
