#nullable enable

using System;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

[SkipLocalsInit]
public sealed unsafe class RadixTree
{
    // Handle encoding (32-bit):
    //   bit 31 clear: a node, at _arena + handle * 32 (all nodes live in one arena, so no table lookup)
    //   bit 31 set (ValueLeaf): a value leaf, bits 0..30 index _vals (see "value leaves" below)
    // NoHandle also has bit 31 set, so test for NoHandle before testing ValueLeaf.
    private const uint NoHandle = 0xFFFF_FFFFu;
    private const uint ValueLeaf = 0x8000_0000u;
    private const uint ValueMask = 0x7FFF_FFFFu;
    private const int FirstNodeChunkBytes = 4096; // first chunk of each node kind (Node256 starts at four nodes, 4608 B)
    private const nuint MaxChunkBytes = 1u << 18; // each kind's chunks, carved from the arena, grow to 256 KB
    private const ulong MaxArenaBytes = ( ulong ) ValueMask << 5; // keeps every node handle below ValueLeaf

    // Longest key Insert accepts: LabelLen is a byte, and the Insert/Remove path buffers hold 256 entries
    // (one per edge of a key, plus the root). Lookups accept keys of any length.
    private const int MaxKeyLength = 255;
    private const int PathCapacity = 256;

    // Most keys a tree holds: Count is an int, and the value-slot reserve below must always fit in ValueMask slots.
    private const int DefaultMaxCount = int.MaxValue - 2;

    // Insert and Remove first reserve everything they may allocate (EnsureRoom): arena room for one new
    // chunk per node kind, ValueReserve value slots and ExtReserve external labels of every size class.
    // An operation allocates at most one node per kind, two value leaves and three labels, so once the
    // reserve is in place nothing it allocates can fail: it either fails before it changes the tree, or
    // completes. Running out of a reserve mid-operation is a bug and stops the process (ReserveViolated).
    private const uint ValueReserve = 2;
    private const int ExtReserve = 3;

#if RADIX_TEST_HOOKS
    // Test builds only: FailGrowthAfter = n makes the (n+1)-th storage growth from now throw, and MaxCount
    // can be lowered to test the key limit.
    internal static int FailGrowthAfter = -1;
    internal static int MaxCount = DefaultMaxCount;

    private static void InjectGrowthFailure( )
    {
        if ( FailGrowthAfter >= 0 && FailGrowthAfter-- == 0 )
        {
            throw new OutOfMemoryException( "injected allocation failure" );
        }
    }
#else
    private const int MaxCount = DefaultMaxCount;
#endif

    // Node kinds stored in Meta bits 0..2:
    private const byte KindLeaf = 0;    // 32 B  (stride32 = 1),  inline label <= 16 B, 0 children
    private const byte KindNode8 = 1;   // 64 B  (stride32 = 2),  inline label <= 8 B,  1..8 children
    private const byte KindNode16 = 2;  // 128 B (stride32 = 4),  inline label <= 32 B, 1..16 children
    private const byte KindNode48 = 3;  // 512 B (stride32 = 16), inline label <= 8 B,  1..48 children
    private const byte KindNode256 = 4; // 1152B (stride32 = 36), inline label <= 80 B, 1..256 children
    private const byte KindMask = 0x07;

    // A node is demoted to the next smaller kind once its child count drops to this. Each is below the smaller
    // kind's capacity, so a node near the boundary does not change kind on every insert and remove.
    private const int Node16DemoteAt = 6;
    private const int Node48DemoteAt = 12;
    private const int Node256DemoteAt = 36;

    // Meta flags:
    private const byte ExtLabelFlag = 0x40;
    private const byte HasValueFlag = 0x80;

    // Node layouts (all start with 16-byte NodeHeader, inline label / ext ptr at offset 16):
    //   Leaf    (32B):   [0..15 Header] [16..31 Label(16)]
    //   Node8   (64B):   [0..15 Header] [16..23 Label(8)] [24..31 Keys(8)] [32..63 Children(8*4)]
    //   Node16  (128B):  [0..15 Header] [16..47 Label(32)] [48..63 Keys(16)] [64..127 Children(16*4)]
    //   Node48  (512B):  [0..15 Header] [16..23 Label(8)] [24..31 UsedMask(8)] [32..63 Bitmap(32)] [64..255 Children(48*4)] [256..511 Index(256)]
    //   Node256 (1152B): [0..15 Header] [16..95 Label(80)] [96..127 Bitmap(32)] [128..1151 Children(256*4)]
    private const int LabelOffset = 16;
    private const int Node8KeysOffset = 24;
    private const int Node8ChildrenOffset = 32;
    private const int Node16KeysOffset = 48;
    private const int Node16ChildrenOffset = 64;
    private const int Node48UsedMaskOffset = 24;
    private const int Node48BitmapOffset = 32;
    private const int Node48ChildrenOffset = 64;
    private const int Node48IndexOffset = 256;
    private const int Node256BitmapOffset = 96;
    private const int Node256ChildrenOffset = 128;

    private const ulong SwarLow = 0x0101_0101_0101_0101UL;
    private const ulong SwarHigh = 0x8080_8080_8080_8080UL;
    private const ulong AllOnes = 0xFFFF_FFFF_FFFF_FFFFUL;

    [StructLayout( LayoutKind.Explicit, Size = 16 )]
    private struct NodeHeader
    {
        [FieldOffset( 0 )] public int SubtreeCount;
        [FieldOffset( 4 )] public ushort ChildCount;
        [FieldOffset( 6 )] public byte LabelLen;
        [FieldOffset( 7 )] public byte Meta;
        [FieldOffset( 8 )] public long Value;
    }

    // Each kind bump-allocates from its current chunk of the arena: units [BumpOff32, BumpLimit32).
    private struct NodePool
    {
        public uint FreeHead;
        public uint BumpOff32;
        public uint BumpLimit32;
        public nuint NextChunkBytes;
    }

    private struct ExtPool
    {
        public byte* FreeHead;
        public int FreeCount;
        public byte* BumpPtr;
        public byte* BumpEnd;
        public nuint NextChunkBytes;
    }

    // Hot read-path fields packed first:
    private byte* _arena; // 128-byte aligned origin inside _arenaBlock
    private uint _rootHandle;

    // The arena only moves in GrowArena, which runs at the start of Insert and Remove, so node pointers
    // stay valid for the rest of an operation. _arenaReserve is the sum of the pools' next chunk sizes:
    // an operation allocates at most one node per kind, so it never needs more fresh arena than that.
    private byte* _arenaBlock;
    private nuint _arenaUsed;
    private nuint _arenaCap;
    private nuint _arenaReserve;

    // Value leaves (one long each); free slots form a list through _valsFree.
    private long* _vals;
    private uint _valsLen;
    private uint _valsCap;
    private uint _valsFree;

    // 5 node size-class pools (inline structs, zero managed sub-allocations):
    private NodePool _pool0; // Leaf    (32B)
    private NodePool _pool1; // Node8   (64B)
    private NodePool _pool2; // Node16  (128B)
    private NodePool _pool3; // Node48  (512B)
    private NodePool _pool4; // Node256 (1152B)

    // 4 external label pools (32B, 64B, 128B, 256B). _extSlack is a lower bound, over the four pools, of the
    // labels each can hand out without allocating memory (free slots plus room in its current chunk).
    private int _extSlack;
    private byte** _extChunks;
    private int _extChunkCount;
    private int _extChunkCap;
    private ExtPool _ext0; // 32B
    private ExtPool _ext1; // 64B
    private ExtPool _ext2; // 128B
    private ExtPool _ext3; // 256B

    public RadixTree( )
    {
        _valsFree = NoHandle;

        _pool0.FreeHead = NoHandle;
        _pool0.NextChunkBytes = FirstNodeChunkBytes;
        _pool1.FreeHead = NoHandle;
        _pool1.NextChunkBytes = FirstNodeChunkBytes;
        _pool2.FreeHead = NoHandle;
        _pool2.NextChunkBytes = FirstNodeChunkBytes;
        _pool3.FreeHead = NoHandle;
        _pool3.NextChunkBytes = FirstNodeChunkBytes;
        _pool4.FreeHead = NoHandle;
        _pool4.NextChunkBytes = 4 * 1152; // 4608 (multiple of 128)

        _arenaReserve = _pool0.NextChunkBytes + _pool1.NextChunkBytes + _pool2.NextChunkBytes
                      + _pool3.NextChunkBytes + _pool4.NextChunkBytes;

        GrowArena( ); // the values and labels are reserved by the first Insert or Remove

        _extChunks = null;
        _extChunkCount = 0;
        _extChunkCap = 0;

        // First label chunks hold 4 labels each and double from there, so small trees stay small.
        _ext0.NextChunkBytes = 4 * 32;
        _ext1.NextChunkBytes = 4 * 64;
        _ext2.NextChunkBytes = 4 * 128;
        _ext3.NextChunkBytes = 4 * 256;

        // Allocate root node as an empty Leaf (SubtreeCount = 0, ChildCount = 0, LabelLen = 0, HasValue = false).
        _rootHandle = AllocNode( KindLeaf, out NodeHeader* root );
        root->SubtreeCount = 0;
        root->ChildCount = 0;
        root->LabelLen = 0;
        root->Meta = KindLeaf;
        root->Value = 0;
    }

    ~RadixTree( )
    {
        if ( _arenaBlock != null )
        {
            NativeMemory.Free( _arenaBlock );
            _arenaBlock = null;
            _arena = null;
        }

        if ( _vals != null )
        {
            NativeMemory.Free( _vals );
            _vals = null;
        }

        byte** extChunks = _extChunks;
        if ( extChunks != null )
        {
            int count = _extChunkCount;
            for ( int i = 0; i < count; i++ )
            {
                NativeMemory.Free( extChunks[i] );
            }

            NativeMemory.Free( extChunks );
            _extChunks = null;
            _extChunkCount = 0;
        }
    }

    public int Count => Done( GetPtr( _arena, _rootHandle )->SubtreeCount );

    // Every public method that reads native memory returns through Done. The finalizer frees that memory,
    // so the tree must stay reachable until the method is finished with its pointers, even when the
    // caller's last use of the tree is this call.
    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    private T Done<T>( T result )
    {
        GC.KeepAlive( this );

        return result;
    }

    // ------------------------------------------------------------ memory helpers

    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    private static NodeHeader* GetPtr( byte* arena, uint handle )
    {
        return ( NodeHeader* ) (arena + (( nuint ) handle << 5));
    }

    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    private static byte* GetLabelPtr( NodeHeader* node, byte meta )
    {
        byte* inlinePtr = ( byte* ) node + LabelOffset;

        return (meta & ExtLabelFlag) == 0 ? inlinePtr : *( byte** ) inlinePtr;
    }

    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    private static int InlineCap( int kind )
    {
        return kind switch
        {
            KindLeaf => 16,
            KindNode8 => 8,
            KindNode16 => 32,
            KindNode48 => 8,
            _ => 80
        };
    }

    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    private static uint Stride32( int kind )
    {
        return kind switch
        {
            KindLeaf => 1u,
            KindNode8 => 2u,
            KindNode16 => 4u,
            KindNode48 => 16u,
            _ => 36u
        };
    }

    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    private ref NodePool GetNodePool( int kind )
    {
        switch ( kind )
        {
            case KindLeaf:
                return ref _pool0;
            case KindNode8:
                return ref _pool1;
            case KindNode16:
                return ref _pool2;
            case KindNode48:
                return ref _pool3;
            default:
                return ref _pool4;
        }
    }

    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    private uint AllocNode( int kind, out NodeHeader* ptr )
    {
        ref NodePool pool = ref GetNodePool( kind );
        uint free = pool.FreeHead;
        if ( free != NoHandle )
        {
            NodeHeader* p = GetPtr( _arena, free );
            pool.FreeHead = *( uint* ) p;
            ptr = p;

            return free;
        }

        uint off = pool.BumpOff32;
        if ( off < pool.BumpLimit32 )
        {
            pool.BumpOff32 = off + Stride32( kind );
            ptr = GetPtr( _arena, off );

            return off;
        }

        return AllocNodeSlow( kind, ref pool, out ptr );
    }

    // Starts a new chunk for one kind. Never moves the arena (see EnsureRoom).
    [MethodImpl( MethodImplOptions.NoInlining )]
    private uint AllocNodeSlow( int kind, ref NodePool pool, out NodeHeader* ptr )
    {
        nuint chunkBytes = pool.NextChunkBytes;
        if ( _arenaCap - _arenaUsed < chunkBytes )
        {
            ReserveViolated( );
        }

        uint start32 = ( uint ) (_arenaUsed >> 5);
        _arenaUsed += chunkBytes;

        pool.BumpOff32 = start32 + Stride32( kind );
        pool.BumpLimit32 = start32 + ( uint ) (chunkBytes >> 5);

        // Double the next chunk up to 256 KB, rounded down to whole nodes (Node256 is 1152 B). Every
        // size stays a multiple of 128, so chunks, and the Node16s in them, stay 128-byte aligned.
        nuint nodeBytes = ( nuint ) Stride32( kind ) << 5;
        nuint maxBytes = MaxChunkBytes / nodeBytes * nodeBytes;
        nuint next = chunkBytes * 2;
        if ( next > maxBytes )
        {
            next = maxBytes;
        }

        _arenaReserve += next - chunkBytes;
        pool.NextChunkBytes = next;

        ptr = GetPtr( _arena, start32 );

        return start32;
    }

    // Called first in Insert and Remove: puts the reserve in place (see ValueReserve). Only this can
    // throw for lack of memory, before the operation changes anything.
    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    private void EnsureRoom( )
    {
        if ( _arenaCap - _arenaUsed < _arenaReserve || _valsCap - _valsLen < ValueReserve || _extSlack < ExtReserve )
        {
            Reserve( );
        }
    }

    [MethodImpl( MethodImplOptions.NoInlining )]
    private void Reserve( )
    {
        if ( _arenaCap - _arenaUsed < _arenaReserve )
        {
            GrowArena( );
        }

        if ( _valsCap - _valsLen < ValueReserve )
        {
            GrowValues( );
        }

        if ( _extSlack < ExtReserve )
        {
            RefillExtPools( );
        }
    }

    // An operation needed more than was reserved for it: a bug. The tree may be half-updated, so do not
    // let a caller catch an exception and go on using it.
    [MethodImpl( MethodImplOptions.NoInlining )]
    private static void ReserveViolated( )
    {
        Environment.FailFast( "RadixTree: allocation reserve exceeded (internal invariant violated)" );
    }

    [MethodImpl( MethodImplOptions.NoInlining )]
    private void GrowArena( )
    {
#if RADIX_TEST_HOOKS
        InjectGrowthFailure( );
#endif

        // Sizes in ulong, so the doubling cannot wrap where nuint is 32 bits.
        ulong used = _arenaUsed;
        ulong need = _arenaReserve;
        ulong want = _arenaCap < 16384 ? 16384UL : ( ulong ) _arenaCap * 2;
        while ( want - used < need && want < MaxArenaBytes )
        {
            want *= 2;
        }

        if ( want > MaxArenaBytes )
        {
            want = MaxArenaBytes;
        }

        if ( want - used < need || want + 128 > ( ulong ) nuint.MaxValue )
        {
            throw new OutOfMemoryException( "radix tree arena is full" );
        }

        nuint cap = ( nuint ) want;
        nuint oldShift = ( nuint ) (_arena - _arenaBlock);
        byte* block = ( byte* ) NativeMemory.Realloc( _arenaBlock, cap + 128 );
        byte* origin = ( byte* ) ((( nuint ) block + 127) & ~( nuint ) 127);
        nuint shift = ( nuint ) (origin - block);
        if ( _arenaBlock != null && shift != oldShift )
        {
            // Realloc kept the bytes but not the 128-byte alignment of the origin: move them.
            Buffer.MemoryCopy( block + oldShift, origin, cap, _arenaUsed );
        }

        _arenaBlock = block;
        _arena = origin;
        _arenaCap = cap;
    }

    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    private void FreeNodeStructOnly( int kind, uint handle, NodeHeader* ptr )
    {
        ref NodePool pool = ref GetNodePool( kind );
        *( uint* ) ptr = pool.FreeHead;
        pool.FreeHead = handle;
    }

    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    private void FreeNodeFull( uint handle, NodeHeader* ptr )
    {
        byte meta = ptr->Meta;
        if ( (meta & ExtLabelFlag) != 0 )
        {
            FreeExtLabel( *( byte** ) (( byte* ) ptr + LabelOffset), ptr->LabelLen );
        }

        FreeNodeStructOnly( meta & KindMask, handle, ptr );
    }

    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    private static int ExtClass( int len )
    {
        if ( len <= 32 )
        {
            return 0;
        }

        if ( len <= 64 )
        {
            return 1;
        }

        if ( len <= 128 )
        {
            return 2;
        }

        return 3;
    }

    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    private ref ExtPool GetExtPool( int cls )
    {
        switch ( cls )
        {
            case 0:
                return ref _ext0;
            case 1:
                return ref _ext1;
            case 2:
                return ref _ext2;
            default:
                return ref _ext3;
        }
    }

    // Takes a label from the reserve (see ExtReserve): never allocates memory.
    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    private byte* AllocExtLabel( int len )
    {
        int cls = ExtClass( len );
        ref ExtPool pool = ref GetExtPool( cls );
        _extSlack--;

        byte* free = pool.FreeHead;
        if ( free != null )
        {
            pool.FreeHead = *( byte** ) free;
            pool.FreeCount--;

            return free;
        }

        byte* bump = pool.BumpPtr;
        if ( bump >= pool.BumpEnd )
        {
            ReserveViolated( );
        }

        pool.BumpPtr = bump + (32 << cls);

        return bump;
    }

    // Gives every label pool room for ExtReserve labels, allocating new chunks where needed.
    [MethodImpl( MethodImplOptions.NoInlining )]
    private void RefillExtPools( )
    {
        int slack = int.MaxValue;
        for ( int cls = 0; cls < 4; cls++ )
        {
            ref ExtPool pool = ref GetExtPool( cls );
            int slotBytes = 32 << cls;
            if ( pool.FreeCount + ( int ) ((pool.BumpEnd - pool.BumpPtr) / slotBytes) < ExtReserve )
            {
                // Keep what is left of the current chunk on the free list, then start a new chunk.
                for ( byte* p = pool.BumpPtr; p < pool.BumpEnd; p += slotBytes )
                {
                    *( byte** ) p = pool.FreeHead;
                    pool.FreeHead = p;
                    pool.FreeCount++;
                }

                pool.BumpPtr = pool.BumpEnd;
                AddExtChunk( ref pool );
            }

            int available = pool.FreeCount + ( int ) ((pool.BumpEnd - pool.BumpPtr) / slotBytes);
            if ( available < slack )
            {
                slack = available;
            }
        }

        _extSlack = slack;
    }

    private void AddExtChunk( ref ExtPool pool )
    {
#if RADIX_TEST_HOOKS
        InjectGrowthFailure( );
#endif

        if ( _extChunkCount == _extChunkCap )
        {
            int newCap = _extChunkCap == 0 ? 8 : _extChunkCap * 2;
            byte** newArr = ( byte** ) NativeMemory.Alloc( ( nuint ) newCap * ( nuint ) sizeof( byte* ) );
            if ( _extChunks != null )
            {
                Buffer.MemoryCopy( _extChunks, newArr, ( nuint ) newCap * ( nuint ) sizeof( byte* ), ( nuint ) _extChunkCount * ( nuint ) sizeof( byte* ) );
                NativeMemory.Free( _extChunks );
            }

            _extChunks = newArr;
            _extChunkCap = newCap;
        }

        nuint chunkBytes = pool.NextChunkBytes;
        byte* mem = ( byte* ) NativeMemory.Alloc( chunkBytes );
        _extChunks[_extChunkCount++] = mem;
        pool.BumpPtr = mem;
        pool.BumpEnd = mem + chunkBytes;

        nuint next = chunkBytes * 2;
        pool.NextChunkBytes = next <= MaxChunkBytes ? next : MaxChunkBytes;
    }

    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    private void FreeExtLabel( byte* buf, int len )
    {
        int cls = ExtClass( len );
        ref ExtPool pool = ref GetExtPool( cls );
        *( byte** ) buf = pool.FreeHead;
        pool.FreeHead = buf;
        pool.FreeCount++;
    }

    // ------------------------------------------------------------ value leaves
    //
    // Most leaves have a label of just their edge byte (the byte the parent already matched).
    // Such a leaf is stored as a bare value in _vals, and its handle has ValueLeaf set, so a parent
    // knows the child is a leaf, and its label, without loading it.

    // True for a node in the arena; false for NoHandle and for value leaves (both have bit 31 set).
    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    private static bool IsNode( uint handle ) => ( int ) handle >= 0;

    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    private static bool IsValueLeaf( uint handle ) => ( int ) handle < 0 && handle != NoHandle;

    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    private uint AllocValueLeaf( long value )
    {
        uint idx = _valsFree;
        if ( idx != NoHandle )
        {
            _valsFree = ( uint ) _vals[idx];
        }
        else
        {
            if ( _valsLen == _valsCap )
            {
                ReserveViolated( ); // EnsureRoom keeps ValueReserve slots
            }

            idx = _valsLen++;
        }

        _vals[idx] = value;

        return idx | ValueLeaf;
    }

    [MethodImpl( MethodImplOptions.NoInlining )]
    private void GrowValues( )
    {
#if RADIX_TEST_HOOKS
        InjectGrowthFailure( );
#endif

        // Index ValueMask would make the handle equal NoHandle, so at most ValueMask slots (0 .. ValueMask - 1).
        ulong cap = _valsCap == 0 ? 1024UL : ( ulong ) _valsCap * 2;
        if ( cap > ValueMask )
        {
            cap = ValueMask;
        }

        ulong bytes = cap * sizeof( long );
        if ( cap <= _valsCap || bytes > ( ulong ) nuint.MaxValue )
        {
            throw new OutOfMemoryException( "too many leaves" );
        }

        _vals = ( long* ) NativeMemory.Realloc( _vals, ( nuint ) bytes );
        _valsCap = ( uint ) cap;
    }

    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    private void FreeValueLeaf( uint handle )
    {
        uint idx = handle & ValueMask;
        _vals[idx] = _valsFree; // free slots hold the next free index
        _valsFree = idx;
    }

    [MethodImpl( MethodImplOptions.NoInlining )]
    private static void ThrowKeyTooLong( )
    {
        throw new ArgumentException( "RadixTree keys are at most " + MaxKeyLength + " bytes long", "key" );
    }

    // Creates the leaf for the key bytes src[0..len-1] (len >= 1, src[0] is the edge byte).
    private uint NewLeaf( byte* src, int len, long value )
    {
        if ( len == 1 )
        {
            return AllocValueLeaf( value );
        }

        uint h = AllocNode( KindLeaf, out NodeHeader* leaf );
        leaf->SubtreeCount = 1;
        leaf->ChildCount = 0;
        leaf->Meta = ( byte ) (KindLeaf | HasValueFlag);
        leaf->Value = value;
        InitLabel( leaf, KindLeaf, src, len );

        return h;
    }

    // Replaces a (non-root) leaf whose label is only its edge byte with a value leaf.
    private uint ToValueLeaf( uint handle, NodeHeader* leaf )
    {
        uint v = AllocValueLeaf( leaf->Value );
        FreeNodeFull( handle, leaf );

        return v;
    }

    // Merges a non-root Node8 with one child and no key into that child: the child's label gets the
    // node's label in front. Returns the merged child's handle (a value leaf becomes a regular leaf).
    private uint MergeIntoChild( uint nodeHandle, NodeHeader* node )
    {
        // A node with one child is always a Node8 (a Node16 is demoted at 6 children).
        Debug.Assert( (node->Meta & KindMask) == KindNode8 && node->ChildCount == 1 && node->LabelLen >= 1 );

        uint child = (( uint* ) (( byte* ) node + Node8ChildrenOffset))[0];
        byte* label = GetLabelPtr( node, node->Meta );
        int len = node->LabelLen;
        if ( IsNode( child ) )
        {
            PrependLabel( GetPtr( _arena, child ), label, len );
            FreeNodeFull( nodeHandle, node );

            return child;
        }

        byte* merged = stackalloc byte[256];
        CopyBytes( label, merged, len );
        merged[len] = (( byte* ) node + Node8KeysOffset)[0];

        // Allocate the merged leaf before freeing anything, so a failed allocation changes nothing.
        uint h = NewLeaf( merged, len + 1, _vals[child & ValueMask] );
        FreeValueLeaf( child );
        FreeNodeFull( nodeHandle, node );

        return h;
    }

    // ------------------------------------------------------------ label helpers

    // Assumes len >= 1.
    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    private static void CopyBytes( byte* src, byte* dst, int len )
    {
        if ( len == 1 )
        {
            *dst = *src;

            return;
        }

        if ( len <= 3 )
        {
            *( ushort* ) dst = *( ushort* ) src;
            dst[len - 1] = src[len - 1];

            return;
        }

        if ( len <= 7 )
        {
            *( uint* ) dst = *( uint* ) src;
            *( uint* ) (dst + len - 4) = *( uint* ) (src + len - 4);

            return;
        }

        int i = 0;
        int end = len - 8;
        while ( i < end )
        {
            *( ulong* ) (dst + i) = *( ulong* ) (src + i);
            i += 8;
        }

        *( ulong* ) (dst + end) = *( ulong* ) (src + end);
    }

    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    private void InitLabel( NodeHeader* node, int kind, byte* src, int len )
    {
        node->LabelLen = ( byte ) len;

        if ( len == 0 )
        {
            return;
        }

        byte* inlinePtr = ( byte* ) node + LabelOffset;
        if ( len <= InlineCap( kind ) )
        {
            CopyBytes( src, inlinePtr, len );
        }
        else
        {
            byte* ext = AllocExtLabel( len );
            CopyBytes( src, ext, len );
            *( byte** ) inlinePtr = ext;
            node->Meta |= ExtLabelFlag;
        }
    }

    // Transfers ownership of src's label to dst (which has kind dstKind, and Meta initialized without ExtLabelFlag).
    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    private void MoveLabel( NodeHeader* src, NodeHeader* dst, int dstKind )
    {
        int len = src->LabelLen;
        dst->LabelLen = ( byte ) len;

        if ( len == 0 )
        {
            return;
        }

        byte* srcInline = ( byte* ) src + LabelOffset;
        byte* dstInline = ( byte* ) dst + LabelOffset;
        int dstCap = InlineCap( dstKind );

        if ( (src->Meta & ExtLabelFlag) == 0 )
        {
            if ( len <= dstCap )
            {
                CopyBytes( srcInline, dstInline, len );
            }
            else
            {
                byte* ext = AllocExtLabel( len );
                CopyBytes( srcInline, ext, len );
                *( byte** ) dstInline = ext;
                dst->Meta |= ExtLabelFlag;
            }
        }
        else
        {
            byte* ext = *( byte** ) srcInline;
            if ( len <= dstCap )
            {
                CopyBytes( ext, dstInline, len );
                FreeExtLabel( ext, len );
            }
            else
            {
                *( byte** ) dstInline = ext;
                dst->Meta |= ExtLabelFlag;
            }
        }
    }

    // Drops the first `shift` bytes (1 <= shift < node->LabelLen) from node's label.
    private void ShrinkLabel( NodeHeader* node, int shift )
    {
        int oldLen = node->LabelLen;
        int newLen = oldLen - shift;
        byte* inlinePtr = ( byte* ) node + LabelOffset;

        if ( (node->Meta & ExtLabelFlag) == 0 )
        {
            Buffer.MemoryCopy( inlinePtr + shift, inlinePtr, newLen, newLen );
        }
        else
        {
            byte* oldBuf = *( byte** ) inlinePtr;
            int cap = InlineCap( node->Meta & KindMask );
            if ( newLen <= cap )
            {
                CopyBytes( oldBuf + shift, inlinePtr, newLen );
                FreeExtLabel( oldBuf, oldLen );
                node->Meta &= unchecked(( byte ) ~ExtLabelFlag);
            }
            else if ( ExtClass( newLen ) == ExtClass( oldLen ) )
            {
                Buffer.MemoryCopy( oldBuf + shift, oldBuf, newLen, newLen );
            }
            else
            {
                byte* newBuf = AllocExtLabel( newLen );
                CopyBytes( oldBuf + shift, newBuf, newLen );
                FreeExtLabel( oldBuf, oldLen );
                *( byte** ) inlinePtr = newBuf;
            }
        }

        node->LabelLen = ( byte ) newLen;
    }

    // Prepends pPtr[0..pLen-1] to child's existing label.
    private void PrependLabel( NodeHeader* child, byte* pPtr, int pLen )
    {
        int cLen = child->LabelLen;
        int total = pLen + cLen;
        byte* inlinePtr = ( byte* ) child + LabelOffset;

        if ( (child->Meta & ExtLabelFlag) == 0 )
        {
            int cap = InlineCap( child->Meta & KindMask );
            if ( total <= cap )
            {
                Buffer.MemoryCopy( inlinePtr, inlinePtr + pLen, cLen, cLen );
                CopyBytes( pPtr, inlinePtr, pLen );
            }
            else
            {
                byte* newBuf = AllocExtLabel( total );
                CopyBytes( pPtr, newBuf, pLen );
                CopyBytes( inlinePtr, newBuf + pLen, cLen );
                *( byte** ) inlinePtr = newBuf;
                child->Meta |= ExtLabelFlag;
            }
        }
        else
        {
            byte* oldBuf = *( byte** ) inlinePtr;
            if ( ExtClass( total ) == ExtClass( cLen ) )
            {
                Buffer.MemoryCopy( oldBuf, oldBuf + pLen, cLen, cLen );
                CopyBytes( pPtr, oldBuf, pLen );
            }
            else
            {
                byte* newBuf = AllocExtLabel( total );
                CopyBytes( pPtr, newBuf, pLen );
                CopyBytes( oldBuf, newBuf + pLen, cLen );
                FreeExtLabel( oldBuf, cLen );
                *( byte** ) inlinePtr = newBuf;
            }
        }

        child->LabelLen = ( byte ) total;
    }

    // Assumes len >= 1.
    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    private static bool BytesEqual( byte* a, byte* b, int len )
    {
        if ( len == 1 )
        {
            return *a == *b;
        }

        if ( len <= 3 )
        {
            return *( ushort* ) a == *( ushort* ) b && a[len - 1] == b[len - 1];
        }

        if ( len <= 7 )
        {
            return *( uint* ) a == *( uint* ) b && *( uint* ) (a + len - 4) == *( uint* ) (b + len - 4);
        }

        int i = 0;
        int end = len - 8;
        while ( i < end )
        {
            if ( *( ulong* ) (a + i) != *( ulong* ) (b + i) )
            {
                return false;
            }

            i += 8;
        }

        return *( ulong* ) (a + end) == *( ulong* ) (b + end);
    }

    // Assumes a[0] == b[0] and maxLen >= 1.
    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    private static int CommonPrefixLenFrom1( byte* a, byte* b, int maxLen )
    {
        if ( maxLen >= 8 )
        {
            int end = maxLen - 8;
            for ( int i = 0; i < end; i += 8 )
            {
                ulong diff = *( ulong* ) (a + i) ^ *( ulong* ) (b + i);
                if ( diff != 0 )
                {
                    return i + (BitOperations.TrailingZeroCount( diff ) >> 3);
                }
            }

            // The final word overlaps the previous word when the length is not a multiple of eight.
            ulong tail = *( ulong* ) (a + end) ^ *( ulong* ) (b + end);

            return tail == 0 ? maxLen : end + (BitOperations.TrailingZeroCount( tail ) >> 3);
        }

        if ( maxLen >= 4 )
        {
            uint diff = *( uint* ) a ^ *( uint* ) b;
            if ( diff != 0 )
            {
                return BitOperations.TrailingZeroCount( diff ) >> 3;
            }

            int end = maxLen - 4;
            uint tail = *( uint* ) (a + end) ^ *( uint* ) (b + end);

            return tail == 0 ? maxLen : end + (BitOperations.TrailingZeroCount( tail ) >> 3);
        }

        int pos = 1;
        while ( pos < maxLen && a[pos] == b[pos] )
        {
            pos++;
        }

        return pos;
    }

    // ------------------------------------------------------------ child lookup & mutation

    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    private static int FindIndexNode8( NodeHeader* node, byte b )
    {
        ulong dup = SwarLow * b;
        ulong m = *( ulong* ) (( byte* ) node + Node8KeysOffset) ^ dup;
        ulong eq = (m - SwarLow) & ~m & SwarHigh;

        return BitOperations.TrailingZeroCount( eq ) >> 3;
    }

    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    private static int FindIndexNode16( NodeHeader* node, byte b )
    {
        ulong dup = SwarLow * b;
        ulong m0 = *( ulong* ) (( byte* ) node + Node16KeysOffset) ^ dup;
        ulong e0 = (m0 - SwarLow) & ~m0 & SwarHigh;
        ulong m1 = *( ulong* ) (( byte* ) node + Node16KeysOffset + 8) ^ dup;
        ulong e1 = (m1 - SwarLow) & ~m1 & SwarHigh;
        int i0 = BitOperations.TrailingZeroCount( e0 ) >> 3;
        int i1 = 8 + (BitOperations.TrailingZeroCount( e1 ) >> 3);

        return e0 != 0 ? i0 : i1;
    }

    // Assumes kind != KindLeaf.
    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    private static uint FindChild( NodeHeader* node, int kind, byte b )
    {
        if ( kind == KindNode8 )
        {
            if ( Vector128.IsHardwareAccelerated )
            {
                // One byte compare per key; bits at or above ChildCount are cleared.
                Vector128<byte> keys = Vector128.CreateScalarUnsafe( *( ulong* ) (( byte* ) node + Node8KeysOffset) ).AsByte( );
                uint m = Vector128.Equals( keys, Vector128.Create( b ) ).ExtractMostSignificantBits( ) & ((1u << node->ChildCount) - 1);

                return m != 0 ? (( uint* ) (( byte* ) node + Node8ChildrenOffset))[BitOperations.TrailingZeroCount( m )] : NoHandle;
            }

            int idx = FindIndexNode8( node, b );

            return idx < node->ChildCount ? (( uint* ) (( byte* ) node + Node8ChildrenOffset))[idx] : NoHandle;
        }

        if ( kind == KindNode16 )
        {
            if ( Vector128.IsHardwareAccelerated )
            {
                Vector128<byte> keys = Vector128.Load( ( byte* ) node + Node16KeysOffset );
                uint m = Vector128.Equals( keys, Vector128.Create( b ) ).ExtractMostSignificantBits( ) & ((1u << node->ChildCount) - 1);

                return m != 0 ? (( uint* ) (( byte* ) node + Node16ChildrenOffset))[BitOperations.TrailingZeroCount( m )] : NoHandle;
            }

            int idx = FindIndexNode16( node, b );

            return idx < node->ChildCount ? (( uint* ) (( byte* ) node + Node16ChildrenOffset))[idx] : NoHandle;
        }

        if ( kind == KindNode48 )
        {
            byte slot = (( byte* ) node + Node48IndexOffset)[b];

            return slot != 0xFF ? (( uint* ) (( byte* ) node + Node48ChildrenOffset))[slot] : NoHandle;
        }

        return (( uint* ) (( byte* ) node + Node256ChildrenOffset))[b];
    }

    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    private static void ReplaceChild( NodeHeader* parent, byte b, uint newChildHandle )
    {
        int kind = parent->Meta & KindMask;
        if ( kind == KindNode8 )
        {
            int idx = FindIndexNode8( parent, b );
            (( uint* ) (( byte* ) parent + Node8ChildrenOffset))[idx] = newChildHandle;

            return;
        }

        if ( kind == KindNode16 )
        {
            int idx = FindIndexNode16( parent, b );
            (( uint* ) (( byte* ) parent + Node16ChildrenOffset))[idx] = newChildHandle;

            return;
        }

        if ( kind == KindNode48 )
        {
            byte slot = (( byte* ) parent + Node48IndexOffset)[b];
            (( uint* ) (( byte* ) parent + Node48ChildrenOffset))[slot] = newChildHandle;

            return;
        }

        (( uint* ) (( byte* ) parent + Node256ChildrenOffset))[b] = newChildHandle;
    }

    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    private static void InsertIntoNode8( NodeHeader* node, byte b, uint childHandle )
    {
        int cnt = node->ChildCount;
        byte* keys = ( byte* ) node + Node8KeysOffset;
        uint* children = ( uint* ) (( byte* ) node + Node8ChildrenOffset);
        int i = cnt;
        while ( i > 0 && keys[i - 1] > b )
        {
            keys[i] = keys[i - 1];
            children[i] = children[i - 1];
            i--;
        }

        keys[i] = b;
        children[i] = childHandle;
        node->ChildCount = ( ushort ) (cnt + 1);
    }

    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    private static void InsertIntoNode16( NodeHeader* node, byte b, uint childHandle )
    {
        int cnt = node->ChildCount;
        byte* keys = ( byte* ) node + Node16KeysOffset;
        uint* children = ( uint* ) (( byte* ) node + Node16ChildrenOffset);
        int i = cnt;
        while ( i > 0 && keys[i - 1] > b )
        {
            keys[i] = keys[i - 1];
            children[i] = children[i - 1];
            i--;
        }

        keys[i] = b;
        children[i] = childHandle;
        node->ChildCount = ( ushort ) (cnt + 1);
    }

    // Adds child (b, childHandle) to node, promoting if full.
    // Returns the resulting handle and pointer of the node (may differ if promoted).
    private uint AddChild( uint nodeHandle, NodeHeader* node, byte b, uint childHandle, out NodeHeader* outNode )
    {
        int kind = node->Meta & KindMask;

        if ( kind == KindLeaf )
        {
            // Promote Leaf -> Node8
            uint newHandle = AllocNode( KindNode8, out NodeHeader* n8 );
            n8->SubtreeCount = node->SubtreeCount;
            n8->ChildCount = 1;
            n8->Meta = ( byte ) (KindNode8 | (node->Meta & HasValueFlag));
            n8->Value = node->Value;
            MoveLabel( node, n8, KindNode8 );

            *( ulong* ) (( byte* ) n8 + Node8KeysOffset) = AllOnes;
            (( byte* ) n8 + Node8KeysOffset)[0] = b;
            (( uint* ) (( byte* ) n8 + Node8ChildrenOffset))[0] = childHandle;

            FreeNodeStructOnly( KindLeaf, nodeHandle, node );
            outNode = n8;

            return newHandle;
        }

        if ( kind == KindNode8 )
        {
            if ( node->ChildCount < 8 )
            {
                InsertIntoNode8( node, b, childHandle );
                outNode = node;

                return nodeHandle;
            }

            // Promote Node8 -> Node16
            uint newHandle = AllocNode( KindNode16, out NodeHeader* n16 );
            n16->SubtreeCount = node->SubtreeCount;
            n16->ChildCount = 8;
            n16->Meta = ( byte ) (KindNode16 | (node->Meta & HasValueFlag));
            n16->Value = node->Value;
            MoveLabel( node, n16, KindNode16 );

            *( ulong* ) (( byte* ) n16 + Node16KeysOffset) = *( ulong* ) (( byte* ) node + Node8KeysOffset);
            *( ulong* ) (( byte* ) n16 + Node16KeysOffset + 8) = AllOnes;
            Buffer.MemoryCopy( ( byte* ) node + Node8ChildrenOffset, ( byte* ) n16 + Node16ChildrenOffset, 32, 32 );

            InsertIntoNode16( n16, b, childHandle );
            FreeNodeStructOnly( KindNode8, nodeHandle, node );
            outNode = n16;

            return newHandle;
        }

        if ( kind == KindNode16 )
        {
            if ( node->ChildCount < 16 )
            {
                InsertIntoNode16( node, b, childHandle );
                outNode = node;

                return nodeHandle;
            }

            // Promote Node16 -> Node48
            uint newHandle = AllocNode( KindNode48, out NodeHeader* n48 );
            n48->SubtreeCount = node->SubtreeCount;
            n48->ChildCount = 17;
            n48->Meta = ( byte ) (KindNode48 | (node->Meta & HasValueFlag));
            n48->Value = node->Value;
            MoveLabel( node, n48, KindNode48 );

            ulong* bm = ( ulong* ) (( byte* ) n48 + Node48BitmapOffset);
            bm[0] = 0;
            bm[1] = 0;
            bm[2] = 0;
            bm[3] = 0;
            byte* idxTbl = ( byte* ) n48 + Node48IndexOffset;
            new Span<byte>( idxTbl, 256 ).Fill( 0xFF );

            byte* oldKeys = ( byte* ) node + Node16KeysOffset;
            uint* oldChildren = ( uint* ) (( byte* ) node + Node16ChildrenOffset);
            uint* newChildren = ( uint* ) (( byte* ) n48 + Node48ChildrenOffset);
            for ( int i = 0; i < 16; i++ )
            {
                byte k = oldKeys[i];
                idxTbl[k] = ( byte ) i;
                newChildren[i] = oldChildren[i];
                bm[k >> 6] |= 1UL << (k & 63);
            }

            idxTbl[b] = 16;
            newChildren[16] = childHandle;
            bm[b >> 6] |= 1UL << (b & 63);
            *( ulong* ) (( byte* ) n48 + Node48UsedMaskOffset) = (1UL << 17) - 1UL;

            FreeNodeStructOnly( KindNode16, nodeHandle, node );
            outNode = n48;

            return newHandle;
        }

        if ( kind == KindNode48 )
        {
            if ( node->ChildCount < 48 )
            {
                ulong* usedMaskPtr = ( ulong* ) (( byte* ) node + Node48UsedMaskOffset);
                int slot = BitOperations.TrailingZeroCount( ~(*usedMaskPtr) );
                *usedMaskPtr |= 1UL << slot;

                (( byte* ) node + Node48IndexOffset)[b] = ( byte ) slot;
                (( uint* ) (( byte* ) node + Node48ChildrenOffset))[slot] = childHandle;
                (( ulong* ) (( byte* ) node + Node48BitmapOffset))[b >> 6] |= 1UL << (b & 63);
                node->ChildCount++;
                outNode = node;

                return nodeHandle;
            }

            // Promote Node48 -> Node256
            uint newHandle = AllocNode( KindNode256, out NodeHeader* n256 );
            n256->SubtreeCount = node->SubtreeCount;
            n256->ChildCount = 49;
            n256->Meta = ( byte ) (KindNode256 | (node->Meta & HasValueFlag));
            n256->Value = node->Value;
            MoveLabel( node, n256, KindNode256 );

            ulong* oldBm = ( ulong* ) (( byte* ) node + Node48BitmapOffset);
            ulong* newBm = ( ulong* ) (( byte* ) n256 + Node256BitmapOffset);
            newBm[0] = oldBm[0];
            newBm[1] = oldBm[1];
            newBm[2] = oldBm[2];
            newBm[3] = oldBm[3];

            uint* newChildren = ( uint* ) (( byte* ) n256 + Node256ChildrenOffset);
            new Span<uint>( newChildren, 256 ).Fill( NoHandle );

            byte* oldIdx = ( byte* ) node + Node48IndexOffset;
            uint* oldChildren = ( uint* ) (( byte* ) node + Node48ChildrenOffset);
            for ( int w = 0; w < 4; w++ )
            {
                ulong bits = oldBm[w];
                int baseKey = w << 6;
                while ( bits != 0 )
                {
                    int k = baseKey + BitOperations.TrailingZeroCount( bits );
                    bits &= bits - 1;
                    newChildren[k] = oldChildren[oldIdx[k]];
                }
            }

            newChildren[b] = childHandle;
            newBm[b >> 6] |= 1UL << (b & 63);

            FreeNodeStructOnly( KindNode48, nodeHandle, node );
            outNode = n256;

            return newHandle;
        }

        // Node256
        (( uint* ) (( byte* ) node + Node256ChildrenOffset))[b] = childHandle;
        (( ulong* ) (( byte* ) node + Node256BitmapOffset))[b >> 6] |= 1UL << (b & 63);
        node->ChildCount++;
        outNode = node;

        return nodeHandle;
    }

    // Removes child byte `b` from node, demoting with hysteresis if appropriate.
    // Returns the resulting handle and pointer of the node (may differ if demoted).
    private uint RemoveChild( uint nodeHandle, NodeHeader* node, byte b, out NodeHeader* outNode )
    {
        int kind = node->Meta & KindMask;

        if ( kind == KindNode8 )
        {
            int idx = FindIndexNode8( node, b );
            int last = node->ChildCount - 1;
            if ( last == 0 )
            {
                // Demote Node8 -> Leaf
                uint newHandle = AllocNode( KindLeaf, out NodeHeader* leaf );
                leaf->SubtreeCount = node->SubtreeCount;
                leaf->ChildCount = 0;
                leaf->Meta = ( byte ) (KindLeaf | (node->Meta & HasValueFlag));
                leaf->Value = node->Value;
                MoveLabel( node, leaf, KindLeaf );
                FreeNodeStructOnly( KindNode8, nodeHandle, node );
                outNode = leaf;

                return newHandle;
            }

            byte* keys = ( byte* ) node + Node8KeysOffset;
            uint* children = ( uint* ) (( byte* ) node + Node8ChildrenOffset);
            for ( int i = idx; i < last; i++ )
            {
                keys[i] = keys[i + 1];
                children[i] = children[i + 1];
            }

            keys[last] = 0xFF;
            node->ChildCount = ( ushort ) last;
            outNode = node;

            return nodeHandle;
        }

        if ( kind == KindNode16 )
        {
            int idx = FindIndexNode16( node, b );
            int last = node->ChildCount - 1;
            byte* keys = ( byte* ) node + Node16KeysOffset;
            uint* children = ( uint* ) (( byte* ) node + Node16ChildrenOffset);
            for ( int i = idx; i < last; i++ )
            {
                keys[i] = keys[i + 1];
                children[i] = children[i + 1];
            }

            keys[last] = 0xFF;
            node->ChildCount = ( ushort ) last;

            if ( last <= Node16DemoteAt )
            {
                // Demote Node16 -> Node8
                uint newHandle = AllocNode( KindNode8, out NodeHeader* n8 );
                n8->SubtreeCount = node->SubtreeCount;
                n8->ChildCount = ( ushort ) last;
                n8->Meta = ( byte ) (KindNode8 | (node->Meta & HasValueFlag));
                n8->Value = node->Value;
                MoveLabel( node, n8, KindNode8 );

                *( ulong* ) (( byte* ) n8 + Node8KeysOffset) = *( ulong* ) keys; // keys[last..7] are already 0xFF
                Buffer.MemoryCopy( children, ( byte* ) n8 + Node8ChildrenOffset, ( nuint ) last * 4u, ( nuint ) last * 4u );
                FreeNodeStructOnly( KindNode16, nodeHandle, node );
                outNode = n8;

                return newHandle;
            }

            outNode = node;

            return nodeHandle;
        }

        if ( kind == KindNode48 )
        {
            byte* idxTbl = ( byte* ) node + Node48IndexOffset;
            int slot = idxTbl[b];
            idxTbl[b] = 0xFF;
            *( ulong* ) (( byte* ) node + Node48UsedMaskOffset) &= ~(1UL << slot);
            ulong* bm = ( ulong* ) (( byte* ) node + Node48BitmapOffset);
            bm[b >> 6] &= ~(1UL << (b & 63));
            int newCount = --node->ChildCount;

            if ( newCount <= Node48DemoteAt )
            {
                // Demote Node48 -> Node16
                uint newHandle = AllocNode( KindNode16, out NodeHeader* n16 );
                n16->SubtreeCount = node->SubtreeCount;
                n16->ChildCount = ( ushort ) newCount;
                n16->Meta = ( byte ) (KindNode16 | (node->Meta & HasValueFlag));
                n16->Value = node->Value;
                MoveLabel( node, n16, KindNode16 );

                byte* n16Keys = ( byte* ) n16 + Node16KeysOffset;
                *( ulong* ) n16Keys = AllOnes;
                *( ulong* ) (n16Keys + 8) = AllOnes;
                uint* n16Children = ( uint* ) (( byte* ) n16 + Node16ChildrenOffset);
                uint* oldChildren = ( uint* ) (( byte* ) node + Node48ChildrenOffset);

                int dst = 0;
                for ( int w = 0; w < 4; w++ )
                {
                    ulong bits = bm[w];
                    int baseKey = w << 6;
                    while ( bits != 0 )
                    {
                        int k = baseKey + BitOperations.TrailingZeroCount( bits );
                        bits &= bits - 1;
                        n16Keys[dst] = ( byte ) k;
                        n16Children[dst] = oldChildren[idxTbl[k]];
                        dst++;
                    }
                }

                FreeNodeStructOnly( KindNode48, nodeHandle, node );
                outNode = n16;

                return newHandle;
            }

            outNode = node;

            return nodeHandle;
        }

        // Node256
        uint* c256 = ( uint* ) (( byte* ) node + Node256ChildrenOffset);
        c256[b] = NoHandle;
        ulong* bm256 = ( ulong* ) (( byte* ) node + Node256BitmapOffset);
        bm256[b >> 6] &= ~(1UL << (b & 63));
        int cnt256 = --node->ChildCount;

        if ( cnt256 <= Node256DemoteAt )
        {
            // Demote Node256 -> Node48
            uint newHandle = AllocNode( KindNode48, out NodeHeader* n48 );
            n48->SubtreeCount = node->SubtreeCount;
            n48->ChildCount = ( ushort ) cnt256;
            n48->Meta = ( byte ) (KindNode48 | (node->Meta & HasValueFlag));
            n48->Value = node->Value;
            MoveLabel( node, n48, KindNode48 );

            ulong* newBm = ( ulong* ) (( byte* ) n48 + Node48BitmapOffset);
            newBm[0] = bm256[0];
            newBm[1] = bm256[1];
            newBm[2] = bm256[2];
            newBm[3] = bm256[3];
            byte* newIdx = ( byte* ) n48 + Node48IndexOffset;
            new Span<byte>( newIdx, 256 ).Fill( 0xFF );
            uint* newChildren = ( uint* ) (( byte* ) n48 + Node48ChildrenOffset);

            int slot = 0;
            for ( int w = 0; w < 4; w++ )
            {
                ulong bits = bm256[w];
                int baseKey = w << 6;
                while ( bits != 0 )
                {
                    int k = baseKey + BitOperations.TrailingZeroCount( bits );
                    bits &= bits - 1;
                    newIdx[k] = ( byte ) slot;
                    newChildren[slot] = c256[k];
                    slot++;
                }
            }

            *( ulong* ) (( byte* ) n48 + Node48UsedMaskOffset) = (1UL << slot) - 1UL;
            FreeNodeStructOnly( KindNode256, nodeHandle, node );
            outNode = n48;

            return newHandle;
        }

        outNode = node;

        return nodeHandle;
    }

    // ------------------------------------------------------------ public operations

    public bool TryGet( ReadOnlySpan<byte> key, out long value )
    {
        byte* arena = _arena;
        NodeHeader* node = GetPtr( arena, _rootHandle );
        int keyLen = key.Length;
        byte meta = node->Meta;

        if ( keyLen == 0 )
        {
            if ( (meta & HasValueFlag) != 0 )
            {
                value = node->Value;

                return Done( true );
            }

            value = 0;

            return Done( false );
        }

        int kind = meta & KindMask;
        if ( kind == KindLeaf )
        {
            value = 0;

            return Done( false );
        }

        fixed ( byte* keyPtr = key )
        {
            uint h = FindChild( node, kind, keyPtr[0] );
            int pos = 0;

            while ( true )
            {
                if ( !IsNode( h ) )
                {
                    // NoHandle, or a value leaf whose whole label is the byte at pos: decided without touching it.
                    if ( IsValueLeaf( h ) && pos + 1 == keyLen )
                    {
                        value = _vals[h & ValueMask];

                        return Done( true );
                    }

                    value = 0;

                    return Done( false );
                }

                node = GetPtr( arena, h );
                int labelLen = node->LabelLen;
                int nextPos = pos + labelLen;
                meta = node->Meta;
                kind = meta & KindMask;

                if ( kind == KindLeaf )
                {
                    if ( nextPos != keyLen )
                    {
                        value = 0;

                        return Done( false );
                    }

                    // Label byte 0 is the edge byte, already matched by FindChild: compare from byte 1.
                    if ( labelLen > 1 && !BytesEqual( GetLabelPtr( node, meta ) + 1, keyPtr + pos + 1, labelLen - 1 ) )
                    {
                        value = 0;

                        return Done( false );
                    }

                    value = node->Value;

                    return Done( true );
                }

                if ( nextPos > keyLen )
                {
                    value = 0;

                    return Done( false );
                }

                if ( labelLen > 1 && !BytesEqual( GetLabelPtr( node, meta ) + 1, keyPtr + pos + 1, labelLen - 1 ) )
                {
                    value = 0;

                    return Done( false );
                }

                if ( nextPos == keyLen )
                {
                    if ( (meta & HasValueFlag) != 0 )
                    {
                        value = node->Value;

                        return Done( true );
                    }

                    value = 0;

                    return Done( false );
                }

                pos = nextPos;
                h = FindChild( node, kind, keyPtr[pos] );
            }
        }
    }

    public bool TryLongestPrefix( ReadOnlySpan<byte> key, out int length, out long value )
    {
        byte* arena = _arena;
        NodeHeader* node = GetPtr( arena, _rootHandle );
        bool found = false;
        int bestLen = 0;
        long bestVal = 0;

        byte meta = node->Meta;
        if ( (meta & HasValueFlag) != 0 )
        {
            found = true;
            bestVal = node->Value;
        }

        int keyLen = key.Length;
        int kind = meta & KindMask;
        if ( keyLen == 0 || kind == KindLeaf )
        {
            length = bestLen;
            value = bestVal;

            return Done( found );
        }

        fixed ( byte* keyPtr = key )
        {
            uint h = FindChild( node, kind, keyPtr[0] );
            int pos = 0;

            while ( true )
            {
                if ( !IsNode( h ) )
                {
                    if ( h == NoHandle )
                    {
                        break;
                    }

                    // A value leaf: its label is the byte at pos, which the parent already matched.
                    length = pos + 1;
                    value = _vals[h & ValueMask];

                    return Done( true );
                }

                node = GetPtr( arena, h );
                int labelLen = node->LabelLen;
                int nextPos = pos + labelLen;
                if ( nextPos > keyLen )
                {
                    break;
                }

                meta = node->Meta;
                if ( labelLen > 1 && !BytesEqual( GetLabelPtr( node, meta ) + 1, keyPtr + pos + 1, labelLen - 1 ) )
                {
                    break;
                }

                pos = nextPos;
                kind = meta & KindMask;

                if ( kind == KindLeaf )
                {
                    length = pos;
                    value = node->Value;

                    return Done( true );
                }

                if ( (meta & HasValueFlag) != 0 )
                {
                    found = true;
                    bestLen = pos;
                    bestVal = node->Value;
                }

                if ( pos == keyLen )
                {
                    break;
                }

                h = FindChild( node, kind, keyPtr[pos] );
            }
        }

        length = bestLen;
        value = bestVal;

        return Done( found );
    }

    public int PrefixCount( ReadOnlySpan<byte> prefix )
    {
        byte* arena = _arena;
        NodeHeader* node = GetPtr( arena, _rootHandle );
        int prefixLen = prefix.Length;

        if ( prefixLen == 0 )
        {
            return Done( node->SubtreeCount );
        }

        int kind = node->Meta & KindMask;
        if ( kind == KindLeaf )
        {
            return Done( 0 );
        }

        fixed ( byte* prefixPtr = prefix )
        {
            uint h = FindChild( node, kind, prefixPtr[0] );
            int pos = 0;

            while ( true )
            {
                if ( !IsNode( h ) )
                {
                    // A value leaf holds one key, which has the prefix if the prefix ends at its edge byte.
                    return Done( IsValueLeaf( h ) && prefixLen - pos == 1 ? 1 : 0 );
                }

                node = GetPtr( arena, h );
                int labelLen = node->LabelLen;
                int rem = prefixLen - pos;
                byte meta = node->Meta;

                if ( rem <= labelLen )
                {
                    if ( rem > 1 && !BytesEqual( GetLabelPtr( node, meta ) + 1, prefixPtr + pos + 1, rem - 1 ) )
                    {
                        return Done( 0 );
                    }

                    return Done( node->SubtreeCount );
                }

                if ( labelLen > 1 && !BytesEqual( GetLabelPtr( node, meta ) + 1, prefixPtr + pos + 1, labelLen - 1 ) )
                {
                    return Done( 0 );
                }

                pos += labelLen;
                kind = meta & KindMask;
                if ( kind == KindLeaf )
                {
                    return Done( 0 );
                }

                h = FindChild( node, kind, prefixPtr[pos] );
            }
        }
    }

    public int PrefixValues( ReadOnlySpan<byte> prefix, long[] outValues, int limit )
    {
        // The values are written through a pointer: never past the end of outValues.
        if ( limit > outValues.Length )
        {
            limit = outValues.Length;
        }

        if ( limit <= 0 )
        {
            return Done( 0 );
        }

        byte* arena = _arena;
        long* vals = _vals;
        NodeHeader* node = GetPtr( arena, _rootHandle );
        int prefixLen = prefix.Length;

        // Find the node whose subtree holds exactly the keys that start with the prefix.
        if ( prefixLen > 0 )
        {
            int kind = node->Meta & KindMask;
            if ( kind == KindLeaf )
            {
                return Done( 0 );
            }

            fixed ( byte* prefixPtr = prefix )
            {
                uint h = FindChild( node, kind, prefixPtr[0] );
                int pos = 0;

                while ( true )
                {
                    if ( !IsNode( h ) )
                    {
                        if ( !IsValueLeaf( h ) || prefixLen - pos != 1 )
                        {
                            return Done( 0 );
                        }

                        outValues[0] = vals[h & ValueMask];

                        return Done( 1 );
                    }

                    node = GetPtr( arena, h );
                    int labelLen = node->LabelLen;
                    int rem = prefixLen - pos;
                    byte meta = node->Meta;

                    if ( rem <= labelLen )
                    {
                        if ( rem > 1 && !BytesEqual( GetLabelPtr( node, meta ) + 1, prefixPtr + pos + 1, rem - 1 ) )
                        {
                            return Done( 0 );
                        }

                        break;
                    }

                    if ( labelLen > 1 && !BytesEqual( GetLabelPtr( node, meta ) + 1, prefixPtr + pos + 1, labelLen - 1 ) )
                    {
                        return Done( 0 );
                    }

                    pos += labelLen;
                    kind = meta & KindMask;
                    if ( kind == KindLeaf )
                    {
                        return Done( 0 );
                    }

                    h = FindChild( node, kind, prefixPtr[pos] );
                }
            }
        }

        // Collect the values below that node.
        int subCount = node->SubtreeCount;
        if ( subCount == 0 )
        {
            return Done( 0 );
        }

        if ( (node->Meta & KindMask) == KindLeaf )
        {
            outValues[0] = node->Value;

            return Done( 1 );
        }

        fixed ( long* outBase = outValues )
        {
            long* endPtr = subCount <= limit
                ? CollectAll( arena, vals, node, outBase )
                : CollectLimited( arena, vals, node, outBase, outBase + limit );

            return Done( ( int ) (endPtr - outBase) );
        }
    }

    // Walks entire subtree rooted at an internal node `node` (no limit check needed).
    private static long* CollectAll( byte* arena, long* vals, NodeHeader* node, long* outPtr )
    {
        byte meta = node->Meta;
        if ( (meta & HasValueFlag) != 0 )
        {
            *outPtr++ = node->Value;
        }

        int kind = meta & KindMask;
        if ( kind <= KindNode16 )
        {
            uint* children = ( uint* ) (( byte* ) node + (kind == KindNode8 ? Node8ChildrenOffset : Node16ChildrenOffset));
            int cnt = node->ChildCount;

            // Path compression keeps every non-root internal subtree at two values or more.
            int ownValue = (meta & HasValueFlag) >> 7;
            if ( node->SubtreeCount == cnt + ownValue )
            {
                return CopyLeafValues( arena, vals, children, cnt, outPtr );
            }

            // The walk visits nodes in key order, not memory order: request all child nodes at once.
            PrefetchNodes( arena, children, cnt );

            for ( int i = 0; i < cnt; i++ )
            {
                outPtr = CollectChild( arena, vals, children[i], outPtr );
            }

            return outPtr;
        }

        uint* table;
        byte* idxTbl;
        ulong* bm;
        if ( kind == KindNode48 )
        {
            bm = ( ulong* ) (( byte* ) node + Node48BitmapOffset);
            idxTbl = ( byte* ) node + Node48IndexOffset;
            table = ( uint* ) (( byte* ) node + Node48ChildrenOffset);
        }
        else
        {
            bm = ( ulong* ) (( byte* ) node + Node256BitmapOffset);
            idxTbl = null;
            table = ( uint* ) (( byte* ) node + Node256ChildrenOffset);
        }

        for ( int w = 0; w < 4; w++ )
        {
            ulong bits = bm[w];
            int baseKey = w << 6;
            while ( bits != 0 )
            {
                int k = baseKey + BitOperations.TrailingZeroCount( bits );
                bits &= bits - 1;
                outPtr = CollectChild( arena, vals, table[idxTbl != null ? idxTbl[k] : k], outPtr );
            }
        }

        return outPtr;
    }

    // Writes the values below one child: a leaf, a node whose children are all leaves (handled here
    // without a call: most nodes near the bottom of a tree), or else the result of a recursive walk.
    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    private static long* CollectChild( byte* arena, long* vals, uint c, long* outPtr )
    {
        if ( !IsNode( c ) )
        {
            *outPtr = vals[c & ValueMask];

            return outPtr + 1;
        }

        NodeHeader* ch = GetPtr( arena, c );
        byte meta = ch->Meta;
        int kind = meta & KindMask;
        if ( kind == KindLeaf )
        {
            *outPtr = ch->Value;

            return outPtr + 1;
        }

        if ( kind <= KindNode16 )
        {
            int cnt = ch->ChildCount;
            int ownValue = (meta & HasValueFlag) >> 7;
            if ( ch->SubtreeCount == cnt + ownValue )
            {
                if ( ownValue != 0 )
                {
                    *outPtr++ = ch->Value;
                }

                uint* children = ( uint* ) (( byte* ) ch + (kind == KindNode8 ? Node8ChildrenOffset : Node16ChildrenOffset));

                return CopyLeafValues( arena, vals, children, cnt, outPtr );
            }
        }

        return CollectAll( arena, vals, ch, outPtr );
    }

    // Prefetches the first two cache lines (header and keys, and the children of a Node16) of each
    // node among cnt child handles.
    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    private static void PrefetchNodes( byte* arena, uint* children, int cnt )
    {
        if ( !Sse.IsSupported )
        {
            return;
        }

        for ( int i = 0; i < cnt; i++ )
        {
            uint c = children[i];
            if ( IsNode( c ) )
            {
                byte* p = ( byte* ) GetPtr( arena, c );
                Sse.Prefetch0( p );
                Sse.Prefetch0( p + 64 );
            }
        }
    }

    // Writes the values of cnt children that are all leaves.
    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    private static long* CopyLeafValues( byte* arena, long* vals, uint* children, int cnt, long* outPtr )
    {
        for ( uint* end = children + cnt; children < end; children++ )
        {
            uint c = *children;
            *outPtr++ = !IsNode( c ) ? vals[c & ValueMask] : GetPtr( arena, c )->Value;
        }

        return outPtr;
    }

    // Walks subtree rooted at an internal node `node`, stopping once outPtr == outEnd.
    private static long* CollectLimited( byte* arena, long* vals, NodeHeader* node, long* outPtr, long* outEnd )
    {
        byte meta = node->Meta;
        if ( (meta & HasValueFlag) != 0 )
        {
            *outPtr++ = node->Value;
            if ( outPtr == outEnd )
            {
                return outPtr;
            }
        }

        int kind = meta & KindMask;
        if ( kind <= KindNode16 )
        {
            uint* children = ( uint* ) (( byte* ) node + (kind == KindNode8 ? Node8ChildrenOffset : Node16ChildrenOffset));
            int cnt = node->ChildCount;
            for ( int i = 0; i < cnt; i++ )
            {
                uint c = children[i];
                if ( !IsNode( c ) )
                {
                    *outPtr++ = vals[c & ValueMask];
                    if ( outPtr == outEnd )
                    {
                        return outPtr;
                    }

                    continue;
                }

                NodeHeader* ch = GetPtr( arena, c );
                if ( (ch->Meta & KindMask) == KindLeaf )
                {
                    *outPtr++ = ch->Value;
                }
                else
                {
                    outPtr = CollectLimited( arena, vals, ch, outPtr, outEnd );
                }

                if ( outPtr == outEnd )
                {
                    return outPtr;
                }
            }

            return outPtr;
        }

        uint* table;
        byte* idxTbl;
        ulong* bm;
        if ( kind == KindNode48 )
        {
            bm = ( ulong* ) (( byte* ) node + Node48BitmapOffset);
            idxTbl = ( byte* ) node + Node48IndexOffset;
            table = ( uint* ) (( byte* ) node + Node48ChildrenOffset);
        }
        else
        {
            bm = ( ulong* ) (( byte* ) node + Node256BitmapOffset);
            idxTbl = null;
            table = ( uint* ) (( byte* ) node + Node256ChildrenOffset);
        }

        for ( int w = 0; w < 4; w++ )
        {
            ulong bits = bm[w];
            int baseKey = w << 6;
            while ( bits != 0 )
            {
                int k = baseKey + BitOperations.TrailingZeroCount( bits );
                bits &= bits - 1;
                uint c = table[idxTbl != null ? idxTbl[k] : k];
                if ( !IsNode( c ) )
                {
                    *outPtr++ = vals[c & ValueMask];
                }
                else
                {
                    NodeHeader* ch = GetPtr( arena, c );
                    if ( (ch->Meta & KindMask) == KindLeaf )
                    {
                        *outPtr++ = ch->Value;
                    }
                    else
                    {
                        outPtr = CollectLimited( arena, vals, ch, outPtr, outEnd );
                    }
                }

                if ( outPtr == outEnd )
                {
                    return outPtr;
                }
            }
        }

        return outPtr;
    }

    // Called when the tree holds MaxCount keys: throws unless the key is present (an update).
    [MethodImpl( MethodImplOptions.NoInlining )]
    private void CheckCountLimit( ReadOnlySpan<byte> key )
    {
        if ( !TryGet( key, out _ ) )
        {
            throw new InvalidOperationException( "RadixTree holds the maximum number of keys (" + MaxCount + ")" );
        }
    }

    public bool Insert( ReadOnlySpan<byte> key, long value )
    {
        int keyLen = key.Length;
        if ( keyLen > MaxKeyLength )
        {
            ThrowKeyTooLong( );
        }

        EnsureRoom( );

        byte* arena = _arena;
        NodeHeader* root = GetPtr( arena, _rootHandle );

        // At the key limit only updates of present keys are allowed; checked before anything changes.
        if ( root->SubtreeCount >= MaxCount )
        {
            CheckCountLimit( key );
        }

        if ( keyLen == 0 )
        {
            if ( (root->Meta & HasValueFlag) != 0 )
            {
                root->Value = value;

                return Done( false );
            }

            root->Meta |= HasValueFlag;
            root->Value = value;
            root->SubtreeCount++;

            return Done( true );
        }

        fixed ( byte* keyPtr = key )
        {
            byte firstByte = keyPtr[0];
            int rootKind = root->Meta & KindMask;
            uint curHandle = rootKind == KindLeaf ? NoHandle : FindChild( root, rootKind, firstByte );

            if ( curHandle == NoHandle )
            {
                uint leafHandle = NewLeaf( keyPtr, keyLen, value );
                _rootHandle = AddChild( _rootHandle, root, firstByte, leafHandle, out NodeHeader* newRoot );
                newRoot->SubtreeCount++;

                return Done( true );
            }

            // The path down from the root: pathPtrs[i] reaches pathPtrs[i + 1] by the byte pathBytes[i].
            NodeHeader** pathPtrs = stackalloc NodeHeader*[PathCapacity];
            byte* pathBytes = stackalloc byte[PathCapacity];
            pathPtrs[0] = root;
            pathBytes[0] = firstByte;

            if ( IsValueLeaf( curHandle ) )
            {
                return Done( InsertAtValueLeaf( pathPtrs, 0, curHandle, keyPtr, 0, keyLen, value ) );
            }

            int depth = 1;
            NodeHeader* cur = GetPtr( arena, curHandle );
            pathPtrs[1] = cur;
            int pos = 0;

            // Walk down the tree. cur is pathPtrs[depth], and its label starts at keyPtr[pos].
            while ( true )
            {
                int labelLen = cur->LabelLen;
                int rem = keyLen - pos;
                int maxCmp = labelLen < rem ? labelLen : rem;
                byte curMeta = cur->Meta;
                byte* curLabel = GetLabelPtr( cur, curMeta );
                int match = maxCmp > 1 ? CommonPrefixLenFrom1( curLabel, keyPtr + pos, maxCmp ) : 1;

                if ( match < labelLen )
                {
                    // Split cur's edge at `match`. cur is pathPtrs[depth]; its parent pathPtrs[depth - 1]
                    // reaches it by the byte pathBytes[depth - 1], and the split node takes its place there.
                    // Everything is allocated before cur changes, so a failed allocation leaves the tree as it was.
                    uint splitHandle = AllocNode( KindNode8, out NodeHeader* split );
                    byte bOld = curLabel[match];
                    bool newEndsHere = match == rem;

                    split->SubtreeCount = cur->SubtreeCount + 1;
                    *( ulong* ) (( byte* ) split + Node8KeysOffset) = AllOnes;
                    split->Meta = newEndsHere ? ( byte ) (KindNode8 | HasValueFlag) : KindNode8;
                    split->Value = newEndsHere ? value : 0;
                    split->ChildCount = newEndsHere ? ( ushort ) 1 : ( ushort ) 2;
                    InitLabel( split, KindNode8, curLabel, match );

                    uint oldHandle = curHandle;
                    uint leafHandle;
                    if ( (curMeta & KindMask) == KindLeaf && labelLen - match == 1 )
                    {
                        // A leaf left with only its edge byte becomes a value leaf.
                        oldHandle = SplitToValueLeaf( curHandle, cur, keyPtr + pos + match, newEndsHere ? 0 : rem - match, value, out leafHandle );
                    }
                    else
                    {
                        leafHandle = newEndsHere ? NoHandle : NewLeaf( keyPtr + pos + match, rem - match, value );
                        ShrinkLabel( cur, match ); // allocates, if at all, before it changes cur
                    }

                    byte* sKeys = ( byte* ) split + Node8KeysOffset;
                    uint* sChildren = ( uint* ) (( byte* ) split + Node8ChildrenOffset);
                    if ( newEndsHere )
                    {
                        // New key ends inside cur's label.
                        sKeys[0] = bOld;
                        sChildren[0] = oldHandle;
                    }
                    else
                    {
                        // Branch into cur and the new leaf.
                        byte bNew = keyPtr[pos + match];
                        if ( bOld < bNew )
                        {
                            sKeys[0] = bOld;
                            sChildren[0] = oldHandle;
                            sKeys[1] = bNew;
                            sChildren[1] = leafHandle;
                        }
                        else
                        {
                            sKeys[0] = bNew;
                            sChildren[0] = leafHandle;
                            sKeys[1] = bOld;
                            sChildren[1] = oldHandle;
                        }
                    }

                    ReplaceChild( pathPtrs[depth - 1], pathBytes[depth - 1], splitHandle );

                    // Every ancestor of split gains the new key.
                    for ( int i = 0; i < depth; i++ )
                    {
                        pathPtrs[i]->SubtreeCount++;
                    }

                    return Done( true );
                }

                // Full label matched.
                pos += labelLen;
                if ( pos == keyLen )
                {
                    if ( (curMeta & HasValueFlag) != 0 )
                    {
                        cur->Value = value;

                        return Done( false );
                    }

                    cur->Meta = ( byte ) (curMeta | HasValueFlag);
                    cur->Value = value;

                    for ( int i = 0; i <= depth; i++ )
                    {
                        pathPtrs[i]->SubtreeCount++;
                    }

                    return Done( true );
                }

                // The key goes on past cur's label: look for the child at its next byte.
                byte nextB = keyPtr[pos];
                int curKind = curMeta & KindMask;
                uint nextHandle = curKind == KindLeaf ? NoHandle : FindChild( cur, curKind, nextB );

                if ( nextHandle == NoHandle )
                {
                    uint leafHandle = NewLeaf( keyPtr + pos, keyLen - pos, value );
                    uint newCurHandle = AddChild( curHandle, cur, nextB, leafHandle, out NodeHeader* newCur );
                    if ( newCurHandle != curHandle )
                    {
                        ReplaceChild( pathPtrs[depth - 1], pathBytes[depth - 1], newCurHandle );
                        pathPtrs[depth] = newCur;
                    }

                    for ( int i = 0; i <= depth; i++ )
                    {
                        pathPtrs[i]->SubtreeCount++;
                    }

                    return Done( true );
                }

                if ( IsValueLeaf( nextHandle ) )
                {
                    return Done( InsertAtValueLeaf( pathPtrs, depth, nextHandle, keyPtr, pos, keyLen, value ) );
                }

                pathBytes[depth] = nextB;
                depth++;
                curHandle = nextHandle;
                cur = GetPtr( arena, curHandle );
                pathPtrs[depth] = cur;
            }
        }
    }

    // For an edge split that leaves the regular leaf cur with only its edge byte: returns the value leaf
    // that replaces cur, and creates the new key's leaf from newKey[0..newLen-1] (none if newLen is 0).
    // cur is freed after the allocations, except when the new leaf is a regular leaf with an inline label:
    // then cur is freed first, and the new leaf takes its slot and cannot fail.
    [MethodImpl( MethodImplOptions.NoInlining )]
    private uint SplitToValueLeaf( uint curHandle, NodeHeader* cur, byte* newKey, int newLen, long value, out uint leafHandle )
    {
        uint valueLeaf = AllocValueLeaf( cur->Value );

        if ( newLen >= 2 && newLen <= InlineCap( KindLeaf ) )
        {
            FreeNodeFull( curHandle, cur );
            leafHandle = NewLeaf( newKey, newLen, value );
        }
        else
        {
            leafHandle = newLen == 0 ? NoHandle : NewLeaf( newKey, newLen, value );
            FreeNodeFull( curHandle, cur );
        }

        return valueLeaf;
    }

    // Insert where the key's next edge, the byte keyPtr[pos], leads from path[depth] to the value
    // leaf `vh` (path[0..depth] are the nodes on the way down, path[0] the root).
    private bool InsertAtValueLeaf( NodeHeader** path, int depth, uint vh, byte* keyPtr, int pos, int keyLen, long value )
    {
        long* slot = _vals + (vh & ValueMask);
        if ( pos + 1 == keyLen )
        {
            *slot = value;

            return false;
        }

        // The key continues below the leaf: it becomes a Node8 that keeps its value and gets one child.
        // Everything is allocated before the tree changes, so a failed allocation leaves it as it was.
        uint nodeHandle = AllocNode( KindNode8, out NodeHeader* n8 );
        n8->SubtreeCount = 2;
        n8->ChildCount = 1;
        n8->Meta = KindNode8 | HasValueFlag;
        n8->Value = *slot;
        n8->LabelLen = 1;
        (( byte* ) n8)[LabelOffset] = keyPtr[pos];
        *( ulong* ) (( byte* ) n8 + Node8KeysOffset) = AllOnes;
        (( byte* ) n8 + Node8KeysOffset)[0] = keyPtr[pos + 1];

        uint childHandle = vh;
        if ( keyLen - pos - 1 == 1 )
        {
            // The child is a value leaf too: it takes over this slot (the old value is in the Node8 now).
            *slot = value;
        }
        else
        {
            childHandle = NewLeaf( keyPtr + pos + 1, keyLen - pos - 1, value );
            FreeValueLeaf( vh );
        }

        (( uint* ) (( byte* ) n8 + Node8ChildrenOffset))[0] = childHandle;
        ReplaceChild( path[depth], keyPtr[pos], nodeHandle );

        for ( int i = 0; i <= depth; i++ )
        {
            path[i]->SubtreeCount++;
        }

        return true;
    }

    public bool Remove( ReadOnlySpan<byte> key )
    {
        int keyLen = key.Length;
        if ( keyLen > MaxKeyLength )
        {
            return Done( false ); // never inserted; also keeps the path buffers in bounds
        }

        EnsureRoom( );

        byte* arena = _arena;
        NodeHeader* root = GetPtr( arena, _rootHandle );

        if ( keyLen == 0 )
        {
            if ( (root->Meta & HasValueFlag) == 0 )
            {
                return Done( false );
            }

            root->Meta &= unchecked(( byte ) ~HasValueFlag);
            root->SubtreeCount--;

            return Done( true );
        }

        int rootKind = root->Meta & KindMask;
        if ( rootKind == KindLeaf )
        {
            return Done( false );
        }

        fixed ( byte* keyPtr = key )
        {
            byte firstByte = keyPtr[0];
            uint parentHandle = _rootHandle;
            uint curHandle = FindChild( root, rootKind, firstByte );
            if ( curHandle == NoHandle )
            {
                return Done( false );
            }

            // The path down from the root: pathPtrs[i] reaches pathPtrs[i + 1] by the byte pathBytes[i].
            NodeHeader** pathPtrs = stackalloc NodeHeader*[PathCapacity];
            byte* pathBytes = stackalloc byte[PathCapacity];
            pathPtrs[0] = root;
            pathBytes[0] = firstByte;
            int depth = 1;

            if ( IsValueLeaf( curHandle ) )
            {
                if ( keyLen != 1 )
                {
                    return Done( false );
                }

                FreeValueLeaf( curHandle );
                goto RemoveFromParent; // the leaf at depth 1; its parent is the root (parentHandle)
            }

            NodeHeader* cur = GetPtr( arena, curHandle );
            pathPtrs[1] = cur;
            int pos = 0;

            // Walk down the tree. cur is pathPtrs[depth], and its label starts at keyPtr[pos].
            while ( true )
            {
                int labelLen = cur->LabelLen;
                int nextPos = pos + labelLen;
                if ( nextPos > keyLen )
                {
                    return Done( false );
                }

                byte curMeta = cur->Meta;
                if ( labelLen > 1 && !BytesEqual( GetLabelPtr( cur, curMeta ) + 1, keyPtr + pos + 1, labelLen - 1 ) )
                {
                    return Done( false );
                }

                pos = nextPos;
                if ( pos == keyLen )
                {
                    break;
                }

                int curKind = curMeta & KindMask;
                if ( curKind == KindLeaf )
                {
                    return Done( false );
                }

                byte nextB = keyPtr[pos];
                uint nextHandle = FindChild( cur, curKind, nextB );
                if ( nextHandle == NoHandle )
                {
                    return Done( false );
                }

                pathBytes[depth] = nextB;
                depth++;
                parentHandle = curHandle;

                if ( IsValueLeaf( nextHandle ) )
                {
                    if ( pos + 1 != keyLen )
                    {
                        return Done( false );
                    }

                    FreeValueLeaf( nextHandle );
                    goto RemoveFromParent; // the leaf at the new depth; its parent is cur (parentHandle)
                }

                curHandle = nextHandle;
                cur = GetPtr( arena, curHandle );
                pathPtrs[depth] = cur;
            }

            // The key ends at cur: remove its value.
            byte targetMeta = cur->Meta;
            if ( (targetMeta & HasValueFlag) == 0 )
            {
                return Done( false );
            }

            int childCount = cur->ChildCount;
            if ( childCount >= 2 )
            {
                // Keep branching node; just clear its key.
                cur->Meta = ( byte ) (targetMeta & ~HasValueFlag);
                cur->SubtreeCount--;

                for ( int i = 0; i < depth; i++ )
                {
                    pathPtrs[i]->SubtreeCount--;
                }

                return Done( true );
            }

            if ( childCount == 1 )
            {
                // Node8 with 1 child and no remaining key: merge cur into its sole child.
                uint soleChildHandle = MergeIntoChild( curHandle, cur );
                ReplaceChild( pathPtrs[depth - 1], pathBytes[depth - 1], soleChildHandle );

                for ( int i = 0; i < depth; i++ )
                {
                    pathPtrs[i]->SubtreeCount--;
                }

                return Done( true );
            }

            // childCount == 0 (cur is a Leaf): delete cur and remove from parent.
            FreeNodeFull( curHandle, cur );

        RemoveFromParent:
            // Reached for a removed leaf (value leaf or regular leaf), already freed. `depth` is the leaf's
            // depth: its parent is pathPtrs[depth - 1], with handle `parentHandle`, and pathBytes[depth - 1]
            // is the edge byte from the parent to the leaf. pathPtrs[0 .. depth - 1] are the leaf's ancestors.
            int parentDepth = depth - 1;
            NodeHeader* parentPtr = pathPtrs[parentDepth];
            byte parentEdgeByte = pathBytes[parentDepth];
            uint newParentHandle = RemoveChild( parentHandle, parentPtr, parentEdgeByte, out NodeHeader* newParentPtr );

            // If RemoveChild demoted the parent to a new node, link that node in its place.
            if ( newParentHandle != parentHandle )
            {
                if ( parentDepth == 0 )
                {
                    _rootHandle = newParentHandle;
                }
                else
                {
                    ReplaceChild( pathPtrs[parentDepth - 1], pathBytes[parentDepth - 1], newParentHandle );
                }

                pathPtrs[parentDepth] = newParentPtr;
                parentHandle = newParentHandle;
                parentPtr = newParentPtr;
            }

            for ( int i = 0; i <= parentDepth; i++ )
            {
                pathPtrs[i]->SubtreeCount--;
            }

            if ( parentDepth > 0 )
            {
                byte pMeta = parentPtr->Meta;
                if ( (pMeta & KindMask) == KindLeaf )
                {
                    // The parent lost its last child; with only its edge byte as label it becomes a value leaf.
                    if ( parentPtr->LabelLen == 1 )
                    {
                        ReplaceChild( pathPtrs[parentDepth - 1], pathBytes[parentDepth - 1], ToValueLeaf( parentHandle, parentPtr ) );
                    }
                }
                else if ( (pMeta & HasValueFlag) == 0 && parentPtr->ChildCount == 1 )
                {
                    // A non-root parent with no key and one child is merged into that child.
                    uint soleChildHandle = MergeIntoChild( parentHandle, parentPtr );
                    ReplaceChild( pathPtrs[parentDepth - 1], pathBytes[parentDepth - 1], soleChildHandle );
                }
            }

            return Done( true );
        }
    }

    // ------------------------------------------------------------ structural inspection (untimed)

    public int NodeCount( )
    {
        return Done( CountNodes( _arena, GetPtr( _arena, _rootHandle ) ) );
    }

    private static int CountChild( byte* arena, uint h )
    {
        return IsNode( h ) ? CountNodes( arena, GetPtr( arena, h ) ) : 1;
    }

    private static int ChildHeight( byte* arena, uint h )
    {
        return IsNode( h ) ? ComputeHeight( arena, GetPtr( arena, h ) ) : 0;
    }

    private static int CountNodes( byte* arena, NodeHeader* node )
    {
        int kind = node->Meta & KindMask;
        if ( kind == KindLeaf )
        {
            return 1;
        }

        int total = 1;
        if ( kind <= KindNode16 )
        {
            uint* children = ( uint* ) (( byte* ) node + (kind == KindNode8 ? Node8ChildrenOffset : Node16ChildrenOffset));
            int cnt = node->ChildCount;
            for ( int i = 0; i < cnt; i++ )
            {
                total += CountChild( arena, children[i] );
            }

            return total;
        }

        if ( kind == KindNode48 )
        {
            ulong* bm = ( ulong* ) (( byte* ) node + Node48BitmapOffset);
            byte* idxTbl = ( byte* ) node + Node48IndexOffset;
            uint* children = ( uint* ) (( byte* ) node + Node48ChildrenOffset);
            for ( int w = 0; w < 4; w++ )
            {
                ulong bits = bm[w];
                int baseKey = w << 6;
                while ( bits != 0 )
                {
                    int k = baseKey + BitOperations.TrailingZeroCount( bits );
                    bits &= bits - 1;
                    total += CountChild( arena, children[idxTbl[k]] );
                }
            }

            return total;
        }

        // Node256
        {
            ulong* bm = ( ulong* ) (( byte* ) node + Node256BitmapOffset);
            uint* children = ( uint* ) (( byte* ) node + Node256ChildrenOffset);
            for ( int w = 0; w < 4; w++ )
            {
                ulong bits = bm[w];
                int baseKey = w << 6;
                while ( bits != 0 )
                {
                    int k = baseKey + BitOperations.TrailingZeroCount( bits );
                    bits &= bits - 1;
                    total += CountChild( arena, children[k] );
                }
            }

            return total;
        }
    }

    public int Height( )
    {
        return Done( ComputeHeight( _arena, GetPtr( _arena, _rootHandle ) ) );
    }

    private static int ComputeHeight( byte* arena, NodeHeader* node )
    {
        int kind = node->Meta & KindMask;
        if ( kind == KindLeaf )
        {
            return 0;
        }

        int best = 0;
        if ( kind <= KindNode16 )
        {
            uint* children = ( uint* ) (( byte* ) node + (kind == KindNode8 ? Node8ChildrenOffset : Node16ChildrenOffset));
            int cnt = node->ChildCount;
            for ( int i = 0; i < cnt; i++ )
            {
                int h = 1 + ChildHeight( arena, children[i] );
                if ( h > best )
                {
                    best = h;
                }
            }

            return best;
        }

        if ( kind == KindNode48 )
        {
            ulong* bm = ( ulong* ) (( byte* ) node + Node48BitmapOffset);
            byte* idxTbl = ( byte* ) node + Node48IndexOffset;
            uint* children = ( uint* ) (( byte* ) node + Node48ChildrenOffset);
            for ( int w = 0; w < 4; w++ )
            {
                ulong bits = bm[w];
                int baseKey = w << 6;
                while ( bits != 0 )
                {
                    int k = baseKey + BitOperations.TrailingZeroCount( bits );
                    bits &= bits - 1;
                    int h = 1 + ChildHeight( arena, children[idxTbl[k]] );
                    if ( h > best )
                    {
                        best = h;
                    }
                }
            }

            return best;
        }

        // Node256
        {
            ulong* bm = ( ulong* ) (( byte* ) node + Node256BitmapOffset);
            uint* children = ( uint* ) (( byte* ) node + Node256ChildrenOffset);
            for ( int w = 0; w < 4; w++ )
            {
                ulong bits = bm[w];
                int baseKey = w << 6;
                while ( bits != 0 )
                {
                    int k = baseKey + BitOperations.TrailingZeroCount( bits );
                    bits &= bits - 1;
                    int h = 1 + ChildHeight( arena, children[k] );
                    if ( h > best )
                    {
                        best = h;
                    }
                }
            }

            return best;
        }
    }
}
