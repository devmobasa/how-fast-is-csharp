using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

public sealed unsafe class Heap
{
    [StructLayout( LayoutKind.Sequential )]
    private struct Entry
    {
        public long Key;
        public long Value;

        [MethodImpl( MethodImplOptions.AggressiveInlining )]
        public Entry( long key, long value )
        {
            Key = key;
            Value = value;
        }
    }

    private const int EntryAlignment = 128;         // byte alignment of the entry array
    private const int InitialBufferLength = 128;    // entries in the first buffer, sentinel included
    private const int QuadGrowthLimit = 16384;      // Grow quadruples buffers shorter than this and doubles longer ones
    private const int SmallBuildMaxCount = 65536;   // the constructor builds heaps up to this size with HeapifySmall
    private const int FusedSubtreeMaxCount = 32768; // largest subtree that BuildSubtreeFused copies and heapifies at once (512 KB)
    private const int PrefetchThreshold = 2048;     // sift-downs prefetch three levels ahead in larger heaps
    private const int LeafReplaceMaxCount = 16384;  // TryReplace uses ReplaceFromLeaf in heaps up to this size

    // 1-indexed complete binary min-heap in 128-byte aligned native memory:
    // - _entries[0] holds the sentinel (long.MinValue, long.MinValue)
    // - Tree position p (0 <= p < _count) is stored at _entries[p + 1]
    // - Children of index i are 2i and 2i + 1 (always in the same 32B block)
    // - All 8 great-grandchildren 8i .. 8i + 7 lie in a single 128B cache line
    private Entry* _entries;
    private int _count;
    private int _capacity;
    private long _pfSink; // receives the prefetch loads, so the JIT cannot drop them

    public Heap( )
    {
        _entries = null;
        _count = 0;
        _capacity = 0;
    }

    public Heap( long[] keys, long[] values, int count )
    {
        if ( count <= 0 )
        {
            _entries = null;
            _count = 0;
            _capacity = 0;

            return;
        }

        // Reserve 25% virtual headroom (untouched pages cost nothing in NativeMemory,
        // and avoids a full reallocation on workloads like mixed that grow after build).
        int headroom = (count >> 2) + 16;
        int bufLen = (count <= int.MaxValue - headroom) ? count + headroom : count + 1;
        nuint bytes = ( nuint ) bufLen * ( nuint ) sizeof( Entry );

        Entry* arr = ( Entry* ) NativeMemory.AlignedAlloc( bytes, EntryAlignment );
        arr[0] = new Entry( long.MinValue, long.MinValue );

        _entries = arr;
        _count = count;
        _capacity = bufLen - 1;

        nuint n = ( uint ) count;
        fixed ( long* kBase = keys )
        fixed ( long* vBase = values )
        {
            if ( n <= SmallBuildMaxCount )
            {
                CopyRange( arr + 1, kBase, vBase, n );

                if ( n > 1 )
                {
                    HeapifySmall( arr, n );
                }
            }
            else
            {
                BuildSubtreeFused( arr, kBase, vBase, n );
            }
        }
    }

    ~Heap( )
    {
        Entry* ptr = _entries;
        if ( ptr != null )
        {
            _entries = null;
            NativeMemory.AlignedFree( ptr );
        }
    }

    public int Count
    {
        [MethodImpl( MethodImplOptions.AggressiveInlining )]
        get => _count;
    }

    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    public void Slot( int i, out long key, out long value )
    {
        Entry* e = _entries + ( uint ) (i + 1);
        key = e->Key;
        value = e->Value;
    }

    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    public bool TryPeek( out long key, out long value )
    {
        if ( _count != 0 )
        {
            Entry* root = _entries + 1;
            key = root->Key;
            value = root->Value;

            return true;
        }

        key = 0;
        value = 0;

        return false;
    }

    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    public void Push( long key, long value )
    {
        int count = _count;
        if ( count == _capacity )
        {
            Grow( );
        }

        int newCount = count + 1;
        _count = newCount;
        Entry* arr = _entries;
        nuint i = ( uint ) newCount;

        // Compare against the sentinel as well as ordinary parents.
        while ( true )
        {
            nuint parent = i >> 1;
            Entry* entry = arr + parent;
            long parentKey = entry->Key;
            if ( key > parentKey || (key == parentKey && value >= entry->Value) )
            {
                break;
            }

            arr[i] = *entry;
            i = parent;
        }

        arr[i] = new Entry( key, value );
    }

    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    public bool TryPop( out long key, out long value )
    {
        int count = _count;
        if ( count == 0 )
        {
            key = 0;
            value = 0;

            return false;
        }

        Entry* arr = _entries;
        key = arr[1].Key;
        value = arr[1].Value;

        int newCount = count - 1;
        _count = newCount;
        if ( newCount == 0 )
        {
            return true;
        }

        // Load last entry early so any miss overlaps with the sift-down
        long lastK = arr[( uint ) count].Key;
        long lastV = arr[( uint ) count].Value;
        nuint n = ( uint ) newCount;

        // Floyd's sift-down: sift hole all the way to a leaf (1 compare/level),
        // then sift the last entry up (typically 0-2 steps).
        nuint i = 1;
        nuint left = 2;

        // In large heaps, also load the hole's great-grandchildren (8i, one cache line) while they exist,
        // so the miss three levels down overlaps with the work on this level.
        if ( n > PrefetchThreshold )
        {
            nuint pfLimit = n >> 3;
            long pf = 0;
            while ( i <= pfLimit )
            {
                pf ^= arr[i << 3].Key;
                Entry* lPtr = arr + left;
                long lk = lPtr[0].Key;
                long rk = lPtr[1].Key;
                nuint isRight = Unsafe.BitCast<bool, byte>( rk < lk );
                if ( rk == lk )
                {
                    isRight = Unsafe.BitCast<bool, byte>( lPtr[1].Value < lPtr[0].Value );
                }

                arr[i] = lPtr[isRight];
                i = left + isRight;
                left = i << 1;
            }

            _pfSink = pf;
        }

        while ( left < n )
        {
            Entry* lPtr = arr + left;
            long lk = lPtr[0].Key;
            long rk = lPtr[1].Key;
            nuint isRight = Unsafe.BitCast<bool, byte>( rk < lk );
            if ( rk == lk )
            {
                isRight = Unsafe.BitCast<bool, byte>( lPtr[1].Value < lPtr[0].Value );
            }

            arr[i] = lPtr[isRight];
            i = left + isRight;
            left = i << 1;
        }

        // The hole has a single child, the last entry: move it up.
        if ( left == n )
        {
            arr[i] = arr[n];
            i = n;
        }

        // Sift (lastK, lastV) up from leaf i using sentinel at arr[0]
        while ( true )
        {
            nuint p = i >> 1;
            Entry* pe = arr + p;
            long pk = pe->Key;
            if ( lastK >= pk )
            {
                if ( lastK > pk )
                {
                    break;
                }

                long pv = pe->Value;
                if ( lastV >= pv )
                {
                    break;
                }

                arr[i].Key = pk;
                arr[i].Value = pv;
                i = p;
                continue;
            }

            arr[i].Key = pk;
            arr[i].Value = pe->Value;
            i = p;
        }

        arr[i].Key = lastK;
        arr[i].Value = lastV;

        return true;
    }

    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    public bool TryReplace( long key, long value, out long oldKey, out long oldValue )
    {
        int count = _count;
        if ( count == 0 )
        {
            if ( _capacity == 0 )
            {
                Grow( );
            }

            Entry* a = _entries;
            a[1].Key = key;
            a[1].Value = value;
            _count = 1;

            oldKey = 0;
            oldValue = 0;

            return false;
        }

        // A new minimum takes the root's place. Otherwise the entry is sifted down: from a leaf
        // in cache-resident heaps (up to LeafReplaceMaxCount entries), from the root in larger ones.
        Entry* arr = _entries;
        oldKey = arr[1].Key;
        oldValue = arr[1].Value;
        if ( key < oldKey || (key == oldKey && value <= oldValue) )
        {
            arr[1] = new Entry( key, value );
        }
        else if ( count <= LeafReplaceMaxCount )
        {
            ReplaceFromLeaf( arr, ( uint ) count, key, value );
        }
        else
        {
            SiftDownRoot( arr, ( uint ) count, key, value );
        }

        return true;
    }

    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    public void PushPop( long key, long value, out long outKey, out long outValue )
    {
        int count = _count;
        if ( count == 0 )
        {
            outKey = key;
            outValue = value;

            return;
        }

        // An entry that is not larger than the root comes straight back out.
        Entry* arr = _entries;
        long rootKey = arr[1].Key;
        if ( key <= rootKey )
        {
            if ( key < rootKey || value <= arr[1].Value )
            {
                outKey = key;
                outValue = value;

                return;
            }
        }

        outKey = rootKey;
        outValue = arr[1].Value;
        SiftDownRoot( arr, ( uint ) count, key, value );
    }

    // In cache-resident heaps, descend using only the child comparison.
    // Insert the replacement by walking back up from the leaf.
    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    private static void ReplaceFromLeaf( Entry* arr, nuint n, long key, long value )
    {
        // Move the smaller child up until the hole reaches a leaf.
        nuint index = 1;
        nuint child = 2;
        while ( child < n )
        {
            Entry* children = arr + child;
            long leftKey = children[0].Key;
            long rightKey = children[1].Key;
            nuint right = Unsafe.BitCast<bool, byte>( rightKey < leftKey );
            if ( rightKey == leftKey )
            {
                right = Unsafe.BitCast<bool, byte>( children[1].Value < children[0].Value );
            }

            arr[index] = children[right];
            index = child + right;
            child = index << 1;
        }

        if ( child == n )
        {
            arr[index] = arr[n];
            index = n;
        }

        // Walk back up to the slot of the new entry (the sentinel stops the walk at the root).
        while ( true )
        {
            nuint parent = index >> 1;
            Entry* entry = arr + parent;
            long parentKey = entry->Key;
            if ( key > parentKey || (key == parentKey && value >= entry->Value) )
            {
                break;
            }

            arr[index] = *entry;
            index = parent;
        }

        arr[index] = new Entry( key, value );
    }

    // Standard sift-down from root with branchless child selection, early exit,
    // and 3-level-ahead (8*i) cache-line prefetching for large heaps.
    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    private void SiftDownRoot( Entry* arr, nuint n, long key, long value )
    {
        nuint i = 1;
        nuint left = 2;

        if ( n > PrefetchThreshold )
        {
            nuint pfLimit = n >> 3;
            long pf = 0;
            while ( i <= pfLimit )
            {
                pf ^= arr[i << 3].Key;
                Entry* lPtr = arr + left;
                long lk = lPtr[0].Key;
                long rk = lPtr[1].Key;
                nuint isRight = Unsafe.BitCast<bool, byte>( rk < lk );
                if ( rk == lk )
                {
                    isRight = Unsafe.BitCast<bool, byte>( lPtr[1].Value < lPtr[0].Value );
                }

                long ck = Math.Min( lk, rk );
                Entry* cPtr = lPtr + isRight;
                if ( key <= ck )
                {
                    if ( key < ck || value <= cPtr->Value )
                    {
                        _pfSink = pf;
                        arr[i].Key = key;
                        arr[i].Value = value;

                        return;
                    }
                }

                arr[i].Key = ck;
                arr[i].Value = cPtr->Value;
                i = left + isRight;
                left = i << 1;
            }

            _pfSink = pf;
        }

        while ( left < n )
        {
            Entry* lPtr = arr + left;
            long lk = lPtr[0].Key;
            long rk = lPtr[1].Key;
            nuint isRight = Unsafe.BitCast<bool, byte>( rk < lk );
            if ( rk == lk )
            {
                isRight = Unsafe.BitCast<bool, byte>( lPtr[1].Value < lPtr[0].Value );
            }

            long ck = Math.Min( lk, rk );
            Entry* cPtr = lPtr + isRight;
            if ( key <= ck )
            {
                if ( key < ck || value <= cPtr->Value )
                {
                    arr[i].Key = key;
                    arr[i].Value = value;

                    return;
                }
            }

            arr[i].Key = ck;
            arr[i].Value = cPtr->Value;
            i = left + isRight;
            left = i << 1;
        }

        // A single child, the last entry, may still be smaller.
        if ( left == n )
        {
            Entry* cPtr = arr + n;
            long ck = cPtr->Key;
            if ( ck < key || (ck == key && cPtr->Value < value) )
            {
                arr[i].Key = ck;
                arr[i].Value = cPtr->Value;
                i = n;
            }
        }

        arr[i].Key = key;
        arr[i].Value = value;
    }

    [MethodImpl( MethodImplOptions.NoInlining )]
    private void Grow( )
    {
        // Quadruple small buffers and double large ones, up to int.MaxValue entries.
        int oldCap = _capacity;
        int newBufLen;
        if ( oldCap == 0 )
        {
            newBufLen = InitialBufferLength;
        }
        else
        {
            int oldBufLen = oldCap + 1;
            if ( oldBufLen < QuadGrowthLimit )
            {
                newBufLen = oldBufLen << 2;
            }
            else if ( oldBufLen <= (int.MaxValue >> 1) )
            {
                newBufLen = oldBufLen << 1;
            }
            else
            {
                newBufLen = int.MaxValue;
            }
        }

        nuint newBytes = ( nuint ) newBufLen * ( nuint ) sizeof( Entry );
        Entry* next = ( Entry* ) NativeMemory.AlignedAlloc( newBytes, EntryAlignment );

        Entry* old = _entries;
        if ( old != null )
        {
            // Copy the sentinel and all entries.
            nuint copyBytes = ( nuint ) (_count + 1) * ( nuint ) sizeof( Entry );
            Buffer.MemoryCopy( old, next, newBytes, copyBytes );
            _entries = next;
            _capacity = newBufLen - 1;
            NativeMemory.AlignedFree( old );
        }
        else
        {
            // The first buffer: write the sentinel.
            next[0] = new Entry( long.MinValue, long.MinValue );
            _entries = next;
            _capacity = newBufLen - 1;
        }
    }

    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    private static void CopyRange( Entry* dst, long* kp, long* vp, nuint len )
    {
        while ( len >= 4 )
        {
            dst[0].Key = kp[0];
            dst[0].Value = vp[0];
            dst[1].Key = kp[1];
            dst[1].Value = vp[1];
            dst[2].Key = kp[2];
            dst[2].Value = vp[2];
            dst[3].Key = kp[3];
            dst[3].Value = vp[3];

            dst += 4;
            kp += 4;
            vp += 4;
            len -= 4;
        }

        while ( len > 0 )
        {
            dst->Key = *kp;
            dst->Value = *vp;

            dst++;
            kp++;
            vp++;
            len--;
        }
    }

    // Bottom-up Floyd heapify for L2-resident heaps (n <= 65536).
    private static void HeapifySmall( Entry* arr, nuint n )
    {
        nuint half = n >> 1;
        nuint quarter = n >> 2;
        nuint hi = half;
        nuint lo = quarter + 1;

        // Nodes lo .. hi have only leaves below them: one compare-and-swap each.
        // When n is even, node hi has a single child, n.
        if ( (n & 1) == 0 )
        {
            SiftLeafParentSingle( arr, hi, n );

            if ( hi > lo )
            {
                hi--;
                for ( nuint idx = hi; idx >= lo; idx-- )
                {
                    SiftLeafParentTwo( arr, idx );
                }
            }
        }
        else
        {
            for ( nuint idx = hi; idx >= lo; idx-- )
            {
                SiftLeafParentTwo( arr, idx );
            }
        }

        // The nodes above them need a full sift-down.
        for ( nuint idx = quarter; idx >= 1; idx-- )
        {
            SiftDownBuild( arr, n, idx );
        }
    }

    // Cache-blocked subtree-fused copy + bottom-up heapify for large heaps (n > 65536).
    // Each subtree rooted at r in [s, 2s) has <= 32768 entries (<= 512 KB, fitting in L2),
    // so its entries are copied from (keys, values) and heapified while hot in L2 cache.
    private static void BuildSubtreeFused( Entry* arr, long* kBase, long* vBase, nuint n )
    {
        // Go down until each subtree rooted at level s (nodes s .. 2s - 1) has about n / s <= FusedSubtreeMaxCount entries.
        nuint s = 2;
        while ( (n / s) > FusedSubtreeMaxCount )
        {
            s <<= 1;
        }

        nuint half = n >> 1;
        bool nIsEven = (n & 1) == 0;
        nuint rEnd = s << 1;

        for ( nuint r = s; r < rEnd; r++ )
        {
            // Find the deepest level of subtree r.
            int maxD = 0;
            while ( (r << (maxD + 1)) <= n )
            {
                maxD++;
            }

            // Copy all levels of subtree r into arr (stays resident in L2)
            for ( int d = 0; d <= maxD; d++ )
            {
                nuint lo = r << d;
                nuint hi = ((r + 1) << d) - 1;
                if ( hi > n )
                {
                    hi = n;
                }

                CopyRange( arr + lo, kBase + (lo - 1), vBase + (lo - 1), hi - lo + 1 );
            }

            // Heapify subtree r bottom-up while hot in L2
            for ( int d = maxD - 1; d >= 0; d-- )
            {
                nuint lo = r << d;
                nuint hi = ((r + 1) << d) - 1;
                if ( hi > half )
                {
                    hi = half;
                }

                if ( lo > hi )
                {
                    continue;
                }

                if ( d == maxD - 1 )
                {
                    // Parents of leaves only; when n is even, node half has a single child, n.
                    if ( nIsEven && hi == half )
                    {
                        SiftLeafParentSingle( arr, hi, n );

                        if ( hi == lo )
                        {
                            continue;
                        }

                        hi--;
                    }

                    for ( nuint idx = hi; idx >= lo; idx-- )
                    {
                        SiftLeafParentTwo( arr, idx );
                    }
                }
                else
                {
                    for ( nuint idx = hi; idx >= lo; idx-- )
                    {
                        SiftDownBuild( arr, n, idx );
                    }
                }
            }
        }

        // Copy and heapify the top s - 1 nodes
        CopyRange( arr + 1, kBase, vBase, s - 1 );

        for ( nuint idx = s - 1; idx >= 1; idx-- )
        {
            SiftDownBuild( arr, n, idx );
        }
    }

    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    private static void SiftLeafParentSingle( Entry* arr, nuint idx, nuint child )
    {
        Entry* pPtr = arr + idx;
        Entry* cPtr = arr + child;
        long pk = pPtr->Key;
        long ck = cPtr->Key;
        if ( ck < pk || (ck == pk && cPtr->Value < pPtr->Value) )
        {
            Entry tmp = *pPtr;
            *pPtr = *cPtr;
            *cPtr = tmp;
        }
    }

    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    private static void SiftLeafParentTwo( Entry* arr, nuint idx )
    {
        nuint left = idx << 1;
        Entry* lPtr = arr + left;
        long lk = lPtr[0].Key;
        long rk = lPtr[1].Key;
        nuint isRight = Unsafe.BitCast<bool, byte>( rk < lk );
        if ( rk == lk )
        {
            isRight = Unsafe.BitCast<bool, byte>( lPtr[1].Value < lPtr[0].Value );
        }

        long ck = Math.Min( lk, rk );
        Entry* pPtr = arr + idx;
        long pk = pPtr->Key;
        if ( pk < ck )
        {
            return;
        }

        Entry* cPtr = lPtr + isRight;
        if ( pk == ck && pPtr->Value <= cPtr->Value )
        {
            return;
        }

        Entry tmp = *pPtr;
        *pPtr = *cPtr;
        *cPtr = tmp;
    }

    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    private static void SiftDownBuild( Entry* arr, nuint n, nuint i )
    {
        nuint left = i << 1;
        if ( left >= n )
        {
            if ( left == n )
            {
                SiftLeafParentSingle( arr, i, n );
            }

            return;
        }

        // Check first level before extracting (avoids writes when already heap-ordered)
        Entry* lPtr = arr + left;
        long lk = lPtr[0].Key;
        long rk = lPtr[1].Key;
        nuint isRight = Unsafe.BitCast<bool, byte>( rk < lk );
        if ( rk == lk )
        {
            isRight = Unsafe.BitCast<bool, byte>( lPtr[1].Value < lPtr[0].Value );
        }

        long ck = Math.Min( lk, rk );
        Entry* pPtr = arr + i;
        long key = pPtr->Key;
        if ( key < ck )
        {
            return;
        }

        Entry* cPtr = lPtr + isRight;
        long value = pPtr->Value;
        if ( key == ck && value <= cPtr->Value )
        {
            return;
        }

        // Move the smaller child up; the hole it leaves travels down until (key, value) fits.
        pPtr->Key = ck;
        pPtr->Value = cPtr->Value;
        i = left + isRight;
        left = i << 1;

        while ( left < n )
        {
            lPtr = arr + left;
            lk = lPtr[0].Key;
            rk = lPtr[1].Key;
            isRight = Unsafe.BitCast<bool, byte>( rk < lk );
            if ( rk == lk )
            {
                isRight = Unsafe.BitCast<bool, byte>( lPtr[1].Value < lPtr[0].Value );
            }

            ck = isRight != 0 ? rk : lk;
            cPtr = lPtr + isRight;
            if ( key <= ck )
            {
                if ( key < ck || value <= cPtr->Value )
                {
                    arr[i].Key = key;
                    arr[i].Value = value;

                    return;
                }
            }

            arr[i].Key = ck;
            arr[i].Value = cPtr->Value;
            i = left + isRight;
            left = i << 1;
        }

        // A single child, the last entry, may still be smaller.
        if ( left == n )
        {
            cPtr = arr + n;
            ck = cPtr->Key;
            if ( ck < key || (ck == key && cPtr->Value < value) )
            {
                arr[i].Key = ck;
                arr[i].Value = cPtr->Value;
                i = n;
            }
        }

        arr[i].Key = key;
        arr[i].Value = value;
    }
}
