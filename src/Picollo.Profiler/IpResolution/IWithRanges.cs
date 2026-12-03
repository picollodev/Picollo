using System;
using System.Collections;
using System.Collections.Generic;

namespace Picollo.Profiler.IpResolution;

internal interface IWithRanges
{
    ReadOnlySpan<IpRange> Ranges { get; }
}

// internal interface IWithRanges<T> : IWithRanges, IEnumerable<KeyValuePair<IpRange, T>>
// {
// }
//
// internal class IpRangeSetValueEnumerator<T> : IEnumerator<KeyValuePair<IpRange, T>>
// {
//     private readonly T _value;
//     private readonly IWithRanges _owner;
//     private int _idx;
//
//     public IpRangeSetValueEnumerator(T value, IWithRanges owner)
//     {
//         _value = value;
//         _owner = owner;
//     }
//
//     public bool MoveNext()
//     {
//         if (_idx <= _owner.Ranges.Length)
//         {
//             _idx++;
//             return true;
//         }
//
//         return false;
//     }
//
//     public void Reset() => _idx = 0;
//
//     public KeyValuePair<IpRange, T> Current => new(_owner.Ranges[_idx - 1], _value);
//
//     object IEnumerator.Current => Current;
//
//     public void Dispose() => _idx = _owner.Ranges.Length + 1;
// }