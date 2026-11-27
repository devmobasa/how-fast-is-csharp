using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

public sealed unsafe class SkipList
{
    private const int MaxLevel = 16;
    private const int PoolCount = 12;
    private const uint MaxBlockLines = 128u; // a pool block holds at most 128 cache lines (16 KB)

    // Offset 0 in _arena is both HEAD (no forward link ever points to HEAD) and NIL.
    // First 256 bytes (32 units of 8 bytes) are reserved for HEAD:
    //   [0..15]   unused
    //   [16..143] HEAD.Next[0..31] (levels 0..27 fit in cache line 0)
    private const uint HeadUnits = 32u;
    private const uint InitialCapacityUnits = 64u; // 512 bytes
    private const int ArenaAlignment = 128; // one cache line

    // Each node in _arena is addressed by a 32-bit offset in 8-byte units (up to 32 GB),
    // always 8-byte aligned and packed inside 128-byte cache lines without straddling:
    //   [0..7]             long Key
    //   [8..15]            long Value
    //   [16..16+4*h-1]     uint Next[0..h-1]
    // Height is not stored in nodes; Remove determines it while unlinking.
    private const int ValueOffset = 8;
    private const int NextOffset = 16;

    // Allocation state of one height pool. All positions are arena offsets in 8-byte units.
    private struct PoolState
    {
        public uint FreeHead;
        public uint LineCur;
        public uint LineEnd;
        public uint BlockCur;
        public uint BlockEnd;
        public uint BlockLines;
    }

    [InlineArray( PoolCount )]
    private struct PoolArray
    {
        private PoolState _e0;
    }

    private byte* _arena;
    private ulong _rngState;
    private int _height;
    private int _count;
    private uint _arenaUsed;
    private uint _arenaCap;
    private PoolArray _pools;

    public SkipList( )
    {
        _arena = ( byte* ) NativeMemory.AlignedAlloc( ( nuint ) InitialCapacityUnits << 3, ArenaAlignment );
        NativeMemory.Clear( _arena, ( nuint ) HeadUnits << 3 );
        _arenaUsed = HeadUnits;
        _arenaCap = InitialCapacityUnits;

        _rngState = 0x243F6A8885A308D3UL;
        _height = 0;
        _count = 0;
    }

    ~SkipList( )
    {
        byte* a = _arena;
        if ( a != null )
        {
            _arena = null;
            NativeMemory.AlignedFree( a );
        }
    }

    public int Count => _count;

    public int Height( ) => _height;

    public int LevelCount( int level )
    {
        if ( ( uint ) level >= ( uint ) _height )
        {
            return 0;
        }

        byte* arena = _arena;
        nuint lvlOff = ( nuint ) (NextOffset + (level << 2));
        uint node = *( uint* ) (arena + lvlOff);
        int count = 0;
        while ( node != 0 )
        {
            count++;
            node = *( uint* ) (arena + (( nuint ) node << 3) + lvlOff);
        }

        return count;
    }

    public bool TryGet( long key, out long value )
    {
        int lvl = _height - 1;
        if ( lvl < 0 )
        {
            value = 0;

            return false;
        }

        // Walk down from the top level. stop is the first node >= key seen on a higher level:
        // lower levels cannot pass it, so each level ends there without loading its key again.
        byte* arena = _arena;
        byte* currPtr = arena; // HEAD at offset 0
        uint stop = 0;         // NIL = 0
        nuint lvlOff = ( nuint ) (NextOffset + (lvl << 2));
        do
        {
            uint next = *( uint* ) (currPtr + lvlOff);
            while ( next != stop )
            {
                byte* nextPtr = arena + (( nuint ) next << 3);
                long nk = *( long* ) nextPtr;
                if ( nk < key )
                {
                    currPtr = nextPtr;
                    next = *( uint* ) (nextPtr + lvlOff);
                    continue;
                }

                if ( nk == key )
                {
                    value = *( long* ) (nextPtr + ValueOffset);

                    return true;
                }

                stop = next;
                break;
            }

            lvlOff -= 4;
        } while ( lvlOff >= NextOffset );

        value = 0;

        return false;
    }

    [SkipLocalsInit]
    public bool Insert( long key, long value )
    {
        // find the last node before key on each level, or update the value if key is present
        uint* update = stackalloc uint[MaxLevel];
        byte* arena = _arena;
        int height = _height;
        uint curr = 0; // HEAD
        if ( height > 0 )
        {
            byte* currPtr = arena;
            uint stop = 0; // NIL
            int lvl = height - 1;
            nuint lvlOff = ( nuint ) (NextOffset + (lvl << 2));
            do
            {
                uint next = *( uint* ) (currPtr + lvlOff);
                while ( next != stop )
                {
                    byte* nextPtr = arena + (( nuint ) next << 3);
                    long nk = *( long* ) nextPtr;
                    if ( nk < key )
                    {
                        curr = next;
                        currPtr = nextPtr;
                        next = *( uint* ) (nextPtr + lvlOff);
                        continue;
                    }

                    if ( nk == key )
                    {
                        *( long* ) (nextPtr + ValueOffset) = value;

                        return false;
                    }

                    stop = next;
                    break;
                }

                update[lvl] = curr;
                lvl--;
                lvlOff -= 4;
            } while ( lvl >= 0 );
        }

        // pick the height; levels above the current height start at HEAD
        int newHeight = RandomHeight( );
        if ( newHeight > height )
        {
            for ( int i = height; i < newHeight; i++ )
            {
                update[i] = 0; // HEAD
            }

            _height = newHeight;
        }

        // allocate and fill the node
        uint newNode = AllocNode( newHeight );
        arena = _arena; // reload in case AllocNode grew _arena
        byte* newPtr = arena + (( nuint ) newNode << 3);
        *( long* ) newPtr = key;
        *( long* ) (newPtr + ValueOffset) = value;

        // link it in after update[i] on each of its levels
        uint* newNext = ( uint* ) (newPtr + NextOffset);
        uint* p0 = ( uint* ) (arena + (( nuint ) update[0] << 3) + NextOffset);
        newNext[0] = *p0;
        *p0 = newNode;

        if ( newHeight > 1 )
        {
            for ( int i = 1; i < newHeight; i++ )
            {
                uint* prevNext = ( uint* ) (arena + (( nuint ) update[i] << 3) + NextOffset + (( nuint ) i << 2));
                newNext[i] = *prevNext;
                *prevNext = newNode;
            }
        }

        _count++;

        return true;
    }

    [SkipLocalsInit]
    public bool Remove( long key )
    {
        int height = _height;
        if ( height == 0 )
        {
            return false;
        }

        // find the last node before key on each level
        uint* update = stackalloc uint[MaxLevel];
        byte* arena = _arena;
        uint curr = 0; // HEAD
        byte* currPtr = arena;
        uint stop = 0; // NIL
        int lvl = height - 1;
        nuint lvlOff = ( nuint ) (NextOffset + (lvl << 2));
        do
        {
            uint next = *( uint* ) (currPtr + lvlOff);
            while ( next != stop )
            {
                byte* nextPtr = arena + (( nuint ) next << 3);
                long nk = *( long* ) nextPtr;
                if ( nk < key )
                {
                    curr = next;
                    currPtr = nextPtr;
                    next = *( uint* ) (nextPtr + lvlOff);
                    continue;
                }

                stop = next;
                break;
            }

            update[lvl] = curr;
            lvl--;
            lvlOff -= 4;
        } while ( lvl >= 0 );

        // stop is now the first node >= key, or NIL
        if ( stop == 0 )
        {
            return false;
        }

        byte* targetPtr = arena + (( nuint ) stop << 3);
        if ( *( long* ) targetPtr != key )
        {
            return false;
        }

        // Unlink the node level by level. Its height ends at the first level
        // where the node before it does not link to it.
        uint* targetNext = ( uint* ) (targetPtr + NextOffset);
        *( uint* ) (arena + (( nuint ) update[0] << 3) + NextOffset) = targetNext[0];

        int nodeHeight = 1;
        while ( nodeHeight < height )
        {
            nuint off = ( nuint ) (NextOffset + (nodeHeight << 2));
            uint* prevNext = ( uint* ) (arena + (( nuint ) update[nodeHeight] << 3) + off);
            if ( *prevNext != stop )
            {
                break;
            }

            *prevNext = targetNext[nodeHeight];
            nodeHeight++;
        }

        // if the node reached the top level, drop the levels it leaves empty
        if ( nodeHeight == height )
        {
            uint* headNext = ( uint* ) (arena + NextOffset);
            while ( height > 0 && headNext[height - 1] == 0 )
            {
                height--;
            }

            _height = height;
        }

        FreeNode( stop, nodeHeight );
        _count--;

        return true;
    }

    public int Range( long lo, long hi, long[] outKeys, long[] outVals, int limit )
    {
        if ( limit <= 0 || lo > hi )
        {
            return 0;
        }

        int height = _height;
        if ( height == 0 )
        {
            return 0;
        }

        // find the first node >= lo
        byte* arena = _arena;
        byte* currPtr = arena; // HEAD
        uint stop = 0;         // NIL
        nuint lvlOff = ( nuint ) (NextOffset + ((height - 1) << 2));
        do
        {
            uint next = *( uint* ) (currPtr + lvlOff);
            while ( next != stop )
            {
                byte* nextPtr = arena + (( nuint ) next << 3);
                long nk = *( long* ) nextPtr;
                if ( nk < lo )
                {
                    currPtr = nextPtr;
                    next = *( uint* ) (nextPtr + lvlOff);
                    continue;
                }

                if ( nk == lo )
                {
                    stop = next;
                    goto Scan;
                }

                stop = next;
                break;
            }

            lvlOff -= 4;
        } while ( lvlOff >= NextOffset );

    Scan:
        if ( stop == 0 )
        {
            return 0;
        }

        // Checked once here, so the copy loop below writes without bounds checks.
        if ( ( uint ) limit > ( uint ) outKeys.Length || ( uint ) limit > ( uint ) outVals.Length )
        {
            ThrowOutOfRange( );
        }

        // copy along level 0 until a key passes hi or limit is reached
        ref long kBase = ref MemoryMarshal.GetArrayDataReference( outKeys );
        ref long vBase = ref MemoryMarshal.GetArrayDataReference( outVals );
        int written = 0;
        uint node = stop;
        do
        {
            byte* nodePtr = arena + (( nuint ) node << 3);
            long k = *( long* ) nodePtr;
            if ( k > hi )
            {
                break;
            }

            uint nextNode = *( uint* ) (nodePtr + NextOffset);
            long v = *( long* ) (nodePtr + ValueOffset);
            Unsafe.Add( ref kBase, written ) = k;
            Unsafe.Add( ref vBase, written ) = v;
            written++;
            node = nextNode;
        } while ( node != 0 && written < limit );

        return written;
    }

    // Wyrand PRNG -> geometric(p = 1/4) height in [1, MaxLevel].
    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    private int RandomHeight( )
    {
        unchecked
        {
            ulong s = (_rngState += 0xA0761D6478BD642FUL);
            ulong hi = Math.BigMul( s, s ^ 0xE7037ED1A0B428DBUL, out ulong lo );
            ulong r = lo ^ hi;

            // Each pair of leading zero bits adds a level; the forced bit caps the height at MaxLevel.
            return (BitOperations.LeadingZeroCount( r | (1UL << (64 - 2 * MaxLevel)) ) >> 1) + 1;
        }
    }

    // Separate height pools isolate hot upper-level towers from cold height-1 nodes
    // at both 128-byte cache-line and 16 KB page granularity:
    //   pool 0: h = 1       (24B, 5/line)
    //   pool 1: h = 2       (24B, 5/line)
    //   pool 2: h = 3       (32B, 4/line)
    //   pool 3: h = 4       (32B, 4/line)
    //   pool 4: h = 5       (40B, 3/line)
    //   pool 5: h = 6       (40B, 3/line)
    //   pool 6: h = 7       (64B, 2/line)
    //   pool 7: h = 8       (64B, 2/line)
    //   pool 8: h = 9..10   (64B, 2/line)
    //   pool 9: h = 11..12  (64B, 2/line)
    //   pool 10: h = 13..28 (128B, 1/line)
    //   pool 11: h = 29..32 (256B, 2 lines)
    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    private static int HeightToPool( int h )
    {
        if ( h <= 8 )
        {
            return h - 1;
        }

        if ( h <= 10 )
        {
            return 8;
        }

        if ( h <= 12 )
        {
            return 9;
        }

        if ( h <= 28 )
        {
            return 10;
        }

        return 11;
    }

    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    private static uint PoolSlotUnits( int pool )
    {
        if ( pool < 6 )
        {
            return ( uint ) ((pool >> 1) + 3);
        }

        if ( pool < 10 )
        {
            return 8u;
        }

        return pool == 10 ? 16u : 32u;
    }

    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    private uint AllocNode( int height )
    {
        int pool = HeightToPool( height );
        ref PoolState p = ref Unsafe.Add( ref Unsafe.As<PoolArray, PoolState>( ref _pools ), pool );

        uint idx = p.FreeHead;
        if ( idx != 0 )
        {
            p.FreeHead = *( uint* ) (_arena + (( nuint ) idx << 3));

            return idx;
        }

        idx = p.LineCur;
        if ( idx < p.LineEnd )
        {
            p.LineCur = idx + PoolSlotUnits( pool );

            return idx;
        }

        return AllocSlow( pool );
    }

    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    private void FreeNode( uint idx, int height )
    {
        int pool = HeightToPool( height );
        ref PoolState p = ref Unsafe.Add( ref Unsafe.As<PoolArray, PoolState>( ref _pools ), pool );

        // the free list link is kept in the first word of the freed node
        *( uint* ) (_arena + (( nuint ) idx << 3)) = p.FreeHead;
        p.FreeHead = idx;
    }

    [MethodImpl( MethodImplOptions.NoInlining )]
    private uint AllocSlow( int pool )
    {
        ref PoolState p = ref Unsafe.Add( ref Unsafe.As<PoolArray, PoolState>( ref _pools ), pool );
        uint slotUnits = PoolSlotUnits( pool );

        uint lineStart = p.BlockCur;
        if ( lineStart >= p.BlockEnd )
        {
            // The block is used up: take a new one from the end of the arena. The first block is one
            // line (two for pool 11, whose nodes span two lines), and each next one is four times larger.
            uint lines = p.BlockLines;
            if ( lines == 0 )
            {
                lines = pool == 11 ? 2u : 1u;
            }

            uint nextLines = lines << 2;
            p.BlockLines = nextLines <= MaxBlockLines ? nextLines : MaxBlockLines;

            uint blockUnits = lines << 4; // 128B line = 16 units of 8B
            uint start = _arenaUsed;
            uint needed = start + blockUnits;
            if ( needed > _arenaCap )
            {
                GrowArena( needed );
            }

            _arenaUsed = needed;
            lineStart = start;
            p.BlockEnd = needed;

            // Slots of 4, 8, 16 or 32 units fill each line exactly, so the whole block is one run of slots.
            if ( slotUnits != 3u && slotUnits != 5u )
            {
                p.BlockCur = needed;
                p.LineCur = start + slotUnits;
                p.LineEnd = needed;

                return start;
            }
        }

        // 24B (3 units) and 40B (5 units): 15 usable units per 16-unit (128B) cache line.
        p.BlockCur = lineStart + 16u;
        p.LineCur = lineStart + slotUnits;
        p.LineEnd = lineStart + 15u;

        return lineStart;
    }

    [MethodImpl( MethodImplOptions.NoInlining )]
    private void GrowArena( uint minUnits )
    {
        // Double until large enough; if doubling overflows, take exactly minUnits.
        uint newCap = _arenaCap;
        while ( newCap < minUnits )
        {
            uint doubled = newCap << 1;
            newCap = doubled > newCap ? doubled : minUnits;
        }

        _arena = ( byte* ) NativeMemory.AlignedRealloc( _arena, ( nuint ) newCap << 3, ArenaAlignment );
        _arenaCap = newCap;
    }

    [MethodImpl( MethodImplOptions.NoInlining )]
    private static void ThrowOutOfRange( )
    {
        throw new ArgumentOutOfRangeException( "limit" );
    }
}
