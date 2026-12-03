using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

// ReSharper disable InconsistentNaming

namespace Picollo.Internal.Collections;

/// <summary>
/// Direction to lookup data or move from a starting point.
/// </summary>
[Flags]
public enum Lookup : byte
{
    // NB: do not change binary, we depend on it not only in the helper
    // TODO move all methods that depend on binary layout to the helper

    // equality & direction: three bits
    // middle bit = equality is OK
    // left bit = less
    // right bit - greater

    /// <summary>
    /// Less than.
    /// </summary>
    LT = 0b_0000_0100, // 4

    /// <summary>
    /// Less or equal.
    /// </summary>
    LE = 0b_0000_0110, // 6

    /// <summary>
    /// Equal.
    /// </summary>
    EQ = 0b_0000_0010, // 2

    /// <summary>
    /// Greater or equal.
    /// </summary>
    GE = 0b_0000_0011, // 3

    /// <summary>
    /// Greater than.
    /// </summary>
    GT = 0b_0000_0001 // 1

    // we could continue: 111 - whatever, 000 - no value, 101 - not equal
}

internal class MapTree<TKey, TValue>
    where TKey : IComparable<TKey>
{
    private TValue _value;
    private readonly TKey _key;
    private readonly int _height;

    private MapTree(TKey key, TValue value, int height)
    {
        this._key = key;
        this._value = value;
        this._height = height;
    }

    private MapTree(TKey key, TValue value)
        : this(key, value, 1)
    {
    }

    private sealed class MapTreeNode : MapTree<TKey, TValue>
    {
        internal readonly MapTree<TKey, TValue>? Right;
        internal readonly MapTree<TKey, TValue>? Left;

        public MapTreeNode(
            TKey key,
            TValue value,
            MapTree<TKey, TValue>? left,
            MapTree<TKey, TValue>? right,
            int height)
            : base(key, value, height)
        {
            this.Left = left;
            this.Right = right;
        }
    }

    internal static readonly MapTree<TKey, TValue> Empty = new(default!, default!, 0);

    public int Size() => _height == 0 ? 0 : SizeAux(0, this);

    private static int SizeAux(int acc, MapTree<TKey, TValue>? m)
    {
        while (m != null)
        {
            if (m._height == 1)
                return acc + 1;
            MapTreeNode mn = (MapTreeNode)m;
            int num = SizeAux(acc + 1, mn.Left);
            m = mn.Right;
            acc = num;
        }

        return acc;
    }

    private static MapTree<TKey, TValue> Mk(
        MapTree<TKey, TValue>? l,
        TKey k,
        TValue v,
        MapTree<TKey, TValue>? r)
    {
        int hl = l?._height ?? 0;
        int hr = r?._height ?? 0;
        int m = hl >= hr ? hl : hr;
        return m == 0 ? new MapTree<TKey, TValue>(k, v) : new MapTreeNode(k, v, l, r, m + 1);
    }

    private static MapTree<TKey, TValue> Rebalance(
        MapTree<TKey, TValue>? t1,
        TKey k,
        TValue v,
        MapTree<TKey, TValue>? t2)
    {
        int t1h = t1?._height ?? 0;
        int t2h = t2?._height ?? 0;

        if (t2h > t1h + 2)
        {
            MapTreeNode mapTreeNode = (MapTreeNode)t2!;
            var left = mapTreeNode.Left;
            if ((left?._height ?? 0) <= t1h + 1)
                return Mk(Mk(t1, k, v, mapTreeNode.Left), mapTreeNode._key, mapTreeNode._value, mapTreeNode.Right);
            var t2l = (MapTreeNode)mapTreeNode.Left!;
            return Mk(Mk(t1, k, v, t2l.Left), t2l._key, t2l._value, Mk(t2l.Right, mapTreeNode._key, mapTreeNode._value, mapTreeNode.Right));
        }

        if (t1h <= t2h + 2)
            return Mk(t1, k, v, t2);

        MapTreeNode mapTreeNode1 = (MapTreeNode)t1!;
        var right = mapTreeNode1.Right;

        if ((right?._height ?? 0) <= t2h + 1)
            return Mk(mapTreeNode1.Left, mapTreeNode1._key, mapTreeNode1._value, Mk(mapTreeNode1.Right, k, v, t2));

        var t1r = (MapTreeNode)mapTreeNode1.Right!;
        return Mk(Mk(mapTreeNode1.Left, mapTreeNode1._key, mapTreeNode1._value, t1r.Left), t1r._key, t1r._value, Mk(t1r.Right, k, v, t2));
    }

    public MapTree<TKey, TValue> Add(TKey k, TValue v)
    {
        if (_height == 0)
            return new MapTree<TKey, TValue>(k, v);

        int c = k.CompareTo(_key);
        if (_height == 1)
        {
            return c switch
            {
                < 0 => new MapTreeNode(k, v, null, this, 2),
                0   => new MapTree<TKey, TValue>(k, v),
                _   => new MapTreeNode(k, v, this, null, 2)
            };
        }

        MapTreeNode mn = (MapTreeNode)this;
        return c switch
        {
            < 0 => Rebalance((mn.Left ?? Empty).Add(k, v), mn._key, mn._value, mn.Right),
            0   => new MapTreeNode(k, v, mn.Left, mn.Right, mn._height),
            _   => Rebalance(mn.Left, mn._key, mn._value, (mn.Right ?? Empty).Add(k, v))
        };
    }

    public bool TryGetValue(TKey k, ref TValue v)
    {
        MapTree<TKey, TValue>? current = _height == 0 ? null : this;
        while (current != null)
        {
            int c = k.CompareTo(current._key);
            if (c == 0)
            {
                v = current._value;
                return true;
            }

            if (current._height == 1)
                return false;
            MapTreeNode mn = (MapTreeNode)current;
            current = c >= 0 ? mn.Right : mn.Left;
        }

        return false;
    }

    public MapTree<TKey, TValue> Remove(TKey k)
    {
        if (_height == 0)
            return Empty;

        int c = k.CompareTo(_key);
        if (_height == 1)
            return c == 0 ? Empty : this;

        MapTreeNode mn = (MapTreeNode)this;
        switch (c)
        {
            case < 0:
            {
                var left = mn.Left?.Remove(k);
                return Rebalance(left == Empty ? null : left, mn._key, mn._value, mn.Right);
            }
            case > 0:
            {
                var right = mn.Right?.Remove(k);
                return Rebalance(mn.Left, mn._key, mn._value, right == Empty ? null : right);
            }
        }

        if (mn.Left == null)
            return mn.Right ?? Empty;
        
        if (mn.Right == null)
            return mn.Left;
        
        var (k1, v, right1) = SpliceOutSuccessor(mn.Right);
        return Mk(mn.Left, k1, v, right1);
    }

    private static (TKey Key, TValue Value, MapTree<TKey, TValue>? Remainder) SpliceOutSuccessor(
        MapTree<TKey, TValue> m)
    {
        if (m == null)
            throw new Exception("internal error: Map.spliceOutSuccessor");
        if (m._height == 1)
            return (m._key, m._value, null);
        MapTreeNode mn = (MapTreeNode)m;
        if (mn.Left == null)
            return (mn._key, mn._value, mn.Right);
        var (key, value, left) = SpliceOutSuccessor(mn.Left);
        return (key, value, Mk(left, mn._key, mn._value, mn.Right));
    }

    public (TKey Key, TValue Value) Leftmost()
    {
        var node = GetLeftmostNode();
        return (node._key, node._value);
    }

    private MapTree<TKey, TValue> GetLeftmostNode()
    {
        MapTreeNode nd;
        for (MapTree<TKey, TValue>? current = _height == 0 ? null : this; current != null; current = nd.Left)
        {
            if (current._height == 1)
                return current;
            nd = (MapTreeNode)current;
            if (nd.Left == null)
                return current;
        }

        throw new KeyNotFoundException();
    }

    public (TKey Key, TValue Value) Rightmost()
    {
        var node = GetRightmostNode();
        return (node._key, node._value);
    }

    private MapTree<TKey, TValue> GetRightmostNode()
    {
        MapTreeNode nd;
        for (MapTree<TKey, TValue>? current = _height == 0 ? null : this; current != null; current = nd.Right)
        {
            if (current._height == 1)
                return current;
            nd = (MapTreeNode)current;
            if (nd.Right == null)
                return current;
        }

        throw new KeyNotFoundException();
    }

    public bool TryFindLT(TKey key, out KeyValuePair<TKey, TValue> pair) => TryFind(key, Lookup.LT, out pair);

    public bool TryFindLE(TKey key, out KeyValuePair<TKey, TValue> pair) => TryFind(key, Lookup.LE, out pair);

    public bool TryFindEQ(TKey key, out KeyValuePair<TKey, TValue> pair) => TryFind(key, Lookup.EQ, out pair);

    public bool TryFindGE(TKey key, out KeyValuePair<TKey, TValue> pair) => TryFind(key, Lookup.GE, out pair);

    public bool TryFindGT(TKey key, out KeyValuePair<TKey, TValue> pair) => TryFind(key, Lookup.GT, out pair);

    public ref TValue GetValueRefOrNullRef(TKey key)
    {
        MapTree<TKey, TValue>? current = _height == 0 ? null : this;
        while (current != null)
        {
            int comparison = key.CompareTo(current._key);
            if (comparison == 0)
                return ref current._value;
            if (current._height == 1)
                break;

            var branch = (MapTreeNode)current;
            current = comparison < 0 ? branch.Left : branch.Right;
        }

        return ref Unsafe.NullRef<TValue>();
    }

    public ref TValue? GetValueRefOrAddDefault(TKey key, out bool exists, out MapTree<TKey, TValue> newMap)
    {
        if (_height == 0)
        {
            exists = false;
            // Rotations only copy ancestors and promoted branches, so this leaf keeps its value slot.
            newMap = new MapTree<TKey, TValue>(key, default!);
            return ref newMap._value!;
        }

        int comparison = key.CompareTo(_key);
        if (comparison == 0)
        {
            exists = true;
            newMap = this;
            return ref _value!;
        }

        var branch = this as MapTreeNode;
        bool goLeft = comparison < 0;
        var child = goLeft ? branch?.Left : branch?.Right;
        ref TValue? value = ref (child ?? Empty).GetValueRefOrAddDefault(key, out exists, out var updated);

        newMap = this;
        if (!exists)
        {
            newMap = goLeft
                ? Rebalance(updated, _key, _value, branch?.Right)
                : Rebalance(branch?.Left, _key, _value, updated);
        }

        return ref value;
    }

    public bool TryFind(TKey key, Lookup direction, out KeyValuePair<TKey, TValue> pair)
    {
        ref TValue value = ref TryFindRefOrNullRef(key, direction, out var foundKey);
        if (Unsafe.IsNullRef(ref value))
        {
            pair = default;
            return false;
        }

        pair = new(foundKey, value);
        return true;
    }

    public ref TValue TryFindRefOrNullRef(TKey key, Lookup direction, out TKey foundKey)
    {
        MapTree<TKey, TValue>? lower = null;
        MapTree<TKey, TValue>? upper = null;
        MapTree<TKey, TValue>? current = _height == 0 ? null : this;
        while (current != null)
        {
            int comparison = key.CompareTo(current._key);
            if (comparison == 0)
            {
                if ((direction & Lookup.EQ) != 0)
                {
                    foundKey = current._key;
                    return ref current._value;
                }

                break;
            }

            var branch = current as MapTreeNode;
            if (comparison < 0)
            {
                upper = current;
                current = branch?.Left;
            }
            else
            {
                lower = current;
                current = branch?.Right;
            }
        }

        switch (direction)
        {
            case Lookup.LT:
            case Lookup.LE:
                current = (current as MapTreeNode)?.Left?.GetRightmostNode() ?? lower;
                break;
            case Lookup.GE:
            case Lookup.GT:
                current = (current as MapTreeNode)?.Right?.GetLeftmostNode() ?? upper;
                break;
            default:
                current = null;
                break;
        }

        if (current == null)
        {
            foundKey = default!;
            return ref Unsafe.NullRef<TValue>();
        }

        foundKey = current._key;
        return ref current._value;
    }
}