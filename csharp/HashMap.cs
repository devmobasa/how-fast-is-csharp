using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

public sealed unsafe class HashMap
{
    // Fibonacci hashing: the top bits of key * HashMultiplier pick a key's home slot.
    private const ulong HashMultiplier = 0x9E3779B97F4A7C15UL;
    private const nuint InitialCapacity = 16;
    private const int InitialShift = 60; // 64 - 4
    private const int InitialThreshold = 14; // 16 * 7 / 8

    [StructLayout( LayoutKind.Sequential )]
    private struct Entry
    {
        public long Key;
        public long Value;
    }

    private Entry* _slots;
    private Entry* _slotsEnd;
    private long _zeroValue;
    private bool _hasZero;
    private nuint _mask;
    private int _shift;
    private int _count;
    private int _threshold;

    public HashMap( )
    {
        Entry* slots = ( Entry* ) NativeMemory.AllocZeroed( InitialCapacity, ( nuint ) sizeof( Entry ) );
        _slots = slots;
        _slotsEnd = slots + InitialCapacity;
        _mask = InitialCapacity - 1;
        _shift = InitialShift;
        _count = 0;
        _threshold = InitialThreshold;
    }

    ~HashMap( )
    {
        Entry* slots = _slots;
        if ( slots != null )
        {
            _slots = null;
            NativeMemory.Free( slots );
        }
    }

    public int Count => _count;

    public int Capacity( ) => ( int ) (_mask + 1);

    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    public bool TryGet( long key, out long value )
    {
        if ( key == 0 )
        {
            // Zero marks an empty slot, so the zero key lives in two fields. Reading them
            // here instead of calling out keeps the caller's loop free of calls and spills.
            value = _zeroValue;

            return _hasZero;
        }

        Entry* slots = _slots;
        nuint mask = _mask;
        nuint i = ( nuint ) (unchecked(( ulong ) key * HashMultiplier) >> _shift);
        while ( true )
        {
            Entry* e = slots + i;
            long sk = e->Key;
            if ( sk == key )
            {
                value = e->Value;

                return true;
            }

            if ( sk == 0 )
            {
                Unsafe.SkipInit( out value );

                return false;
            }

            i = (i + 1) & mask;
        }
    }

    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    public bool Insert( long key, long value )
    {
        if ( key == 0 )
        {
            return InsertZero( value );
        }

        Entry* slots = _slots;
        Entry* e = slots + ( nuint ) (unchecked(( ulong ) key * HashMultiplier) >> _shift);
        Entry* end = _slotsEnd;
        while ( true )
        {
            long sk = e->Key;
            if ( sk == key )
            {
                e->Value = value;

                return false;
            }

            if ( sk == 0 )
            {
                if ( _count == _threshold )
                {
                    GrowAndInsert( key, value );

                    return true;
                }

                e->Key = key;
                e->Value = value;
                _count++;

                return true;
            }

            e++;
            if ( e == end )
            {
                e = slots;
            }
        }
    }

    [MethodImpl( MethodImplOptions.NoInlining )]
    private bool InsertZero( long value )
    {
        if ( _hasZero )
        {
            _zeroValue = value;

            return false;
        }

        if ( _count == _threshold )
        {
            Grow( );
        }

        _zeroValue = value;
        _hasZero = true;
        _count++;

        return true;
    }

    [MethodImpl( MethodImplOptions.NoInlining )]
    private void GrowAndInsert( long key, long value )
    {
        Grow( );

        // The key is known to be absent, so it takes the first empty slot from its home.
        Entry* slots = _slots;
        Entry* end = _slotsEnd;
        Entry* e = slots + ( nuint ) (unchecked(( ulong ) key * HashMultiplier) >> _shift);
        while ( e->Key != 0 )
        {
            e++;
            if ( e == end )
            {
                e = slots;
            }
        }

        e->Key = key;
        e->Value = value;
        _count++;
    }

    private void Grow( )
    {
        Entry* oldSlots = _slots;
        Entry* oldEnd = _slotsEnd;
        nuint oldCap = _mask + 1;
        nuint newCap = oldCap << 1;
        int newShift = _shift - 1;

        Entry* newSlots = ( Entry* ) NativeMemory.AllocZeroed( newCap, ( nuint ) sizeof( Entry ) );
        Entry* newEnd = newSlots + newCap;

        // move every entry to its home slot, or the next free one, in the new table
        for ( Entry* src = oldSlots; src < oldEnd; src++ )
        {
            long k = src->Key;
            if ( k == 0 )
            {
                continue;
            }

            Entry* dst = newSlots + ( nuint ) (unchecked(( ulong ) k * HashMultiplier) >> newShift);
            while ( dst->Key != 0 )
            {
                dst++;
                if ( dst == newEnd )
                {
                    dst = newSlots;
                }
            }

            dst->Key = k;
            dst->Value = src->Value;
        }

        _slots = newSlots;
        _slotsEnd = newEnd;
        _mask = newCap - 1;
        _shift = newShift;
        _threshold = ( int ) ((newCap >> 3) * 7); // grow again at 7/8 full

        NativeMemory.Free( oldSlots );
    }

    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    public bool Remove( long key )
    {
        if ( key == 0 )
        {
            return RemoveZero( );
        }

        Entry* slots = _slots;
        Entry* e = slots + ( nuint ) (unchecked(( ulong ) key * HashMultiplier) >> _shift);
        Entry* end = _slotsEnd;
        while ( true )
        {
            long sk = e->Key;
            if ( sk == key )
            {
                _count--;

                // There are no tombstones. If the next slot is empty, the cluster ends here and the
                // slot is just cleared; otherwise BackwardShift moves later entries back.
                Entry* next = e + 1;
                if ( next == end )
                {
                    next = slots;
                }

                if ( next->Key == 0 )
                {
                    e->Key = 0;

                    return true;
                }

                BackwardShift( slots, ( nuint ) (e - slots), ( nuint ) (next - slots) );

                return true;
            }

            if ( sk == 0 )
            {
                return false;
            }

            e++;
            if ( e == end )
            {
                e = slots;
            }
        }
    }

    [MethodImpl( MethodImplOptions.NoInlining )]
    private bool RemoveZero( )
    {
        if ( !_hasZero )
        {
            return false;
        }

        _hasZero = false;
        _count--;

        return true;
    }

    private void BackwardShift( Entry* slots, nuint hole, nuint curr )
    {
        nuint mask = _mask;
        int shift = _shift;
        while ( true )
        {
            Entry* entry = slots + curr;
            long key = entry->Key;
            if ( key == 0 )
            {
                slots[hole].Key = 0;

                return;
            }

            // The entry may fill the hole only if the hole lies between its home slot and its
            // current slot (distances wrap around the table); otherwise it stays in place.
            nuint home = ( nuint ) (unchecked(( ulong ) key * HashMultiplier) >> shift);
            if ( ((curr - home) & mask) >= ((curr - hole) & mask) )
            {
                slots[hole] = *entry;
                hole = curr;
            }

            curr = (curr + 1) & mask;
        }
    }

    public int Scan( long[] outKeys, long[] outVals )
    {
        int count = _count;
        if ( count == 0 )
        {
            return 0;
        }

        fixed ( long* pKeys = outKeys )
        fixed ( long* pVals = outVals )
        {
            nuint outIdx = 0;
            nuint uCount = ( nuint ) count;

            // the zero key is kept outside the table
            if ( _hasZero )
            {
                pKeys[0] = 0;
                pVals[0] = _zeroValue;
                outIdx = 1;
                if ( outIdx == uCount )
                {
                    return count;
                }
            }

            // Copy four slots per step without branches. Every slot is written at its output
            // position, which moves on only past non-empty keys. While outIdx < uCount - 3, at
            // least four keys are left, so p[0..3] are inside the table and all writes stay below count.
            Entry* p = _slots;
            if ( uCount >= 4 )
            {
                nuint safeEnd = uCount - 3;
                while ( outIdx < safeEnd )
                {
                    long k0 = p[0].Key;
                    long v0 = p[0].Value;
                    long k1 = p[1].Key;
                    long v1 = p[1].Value;
                    long k2 = p[2].Key;
                    long v2 = p[2].Value;
                    long k3 = p[3].Key;
                    long v3 = p[3].Value;

                    nuint m0 = Unsafe.BitCast<bool, byte>( k0 != 0 );
                    nuint m1 = Unsafe.BitCast<bool, byte>( k1 != 0 );
                    nuint m2 = Unsafe.BitCast<bool, byte>( k2 != 0 );
                    nuint m3 = Unsafe.BitCast<bool, byte>( k3 != 0 );

                    nuint m01 = m0 + m1;
                    nuint i1 = outIdx + m0;
                    nuint i2 = outIdx + m01;
                    nuint i3 = i2 + m2;

                    pKeys[outIdx] = k0;
                    pVals[outIdx] = v0;
                    pKeys[i1] = k1;
                    pVals[i1] = v1;
                    pKeys[i2] = k2;
                    pVals[i2] = v2;
                    pKeys[i3] = k3;
                    pVals[i3] = v3;

                    outIdx = i2 + (m2 + m3);
                    p += 4;
                }
            }

            // the last few keys, one slot at a time
            while ( outIdx < uCount )
            {
                long k = p->Key;
                long v = p->Value;
                pKeys[outIdx] = k;
                pVals[outIdx] = v;
                outIdx += Unsafe.BitCast<bool, byte>( k != 0 );
                p++;
            }
        }

        return count;
    }
}
