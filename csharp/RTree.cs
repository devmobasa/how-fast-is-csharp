// Based on the generated C# R-tree entry from the Gemini 4 Neon benchmark.
// https://ben-chmarks.com/benchmarks/rtree/solutions/gemini-4-neon_high/csharp/RTree.cs
using System;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

// Node scans use one 512-bit vector per coordinate column (16 slots) and mask the result with
// the node's count, so no branch depends on the count, and the insert path (ChooseSubtree,
// ExpandSlot, SplitNode) has no data-dependent branches: on random data those mispredicted
// dozens of times per insert. Written for AVX-512: Vector512 is portable but emulated (slow)
// without it; the x86-only instructions are guarded.
[SkipLocalsInit]
public sealed unsafe class RTree
{
    private const int M = 16;
    private const int MinFill = 6;
    // Levels are packed into 4 bits (Search's stack, Nearest's queue keys). A tree of 2^27
    // nodes (MaxNodes) is at most about 12 levels high, so 16 is never reached.
    private const int MaxHeight = 16;
    private const int LevelBits = 4;
    // Node ids are packed into 27 bits in Search's stack.
    private const int MaxNodes = 1 << 27;
    private const int NodeIdBits = 27;
    // Entries on the depth-first stacks of Search, SearchPoint and NearestExact: at most
    // 1 + 15 * (MaxHeight - 1) < 256.
    private const int SearchStackCap = 256;

    // Each node stores four contiguous coordinate arrays of M entries. Unused slots hold an
    // empty sentinel box, but scans do not rely on it: a very wide or inverted query (or a
    // coordinate outside [0, 2^22)) can match it, and an unused slot's id is stale, so every
    // scan masks its slots with the node's count (UsedSlots, UsedLanes).
    private const int SentinelLo = 1 << 22;
    private const int SentinelHi = -1;
    private const int X1Offset = M;
    private const int Y0Offset = 2 * M;
    private const int Y1Offset = 3 * M;

    // Node ids index the node pool and the count pool. A node is 320 bytes: its four
    // coordinate columns (one 64-byte line each) followed by its 16 entry ids or child nodes,
    // so a node's ids are next to its boxes rather than in a separate array.
    private const int NodeInts = 5 * M;
    private const int IdsOffset = 4 * M;
    private const int InitialPoolCap = 16;
    // The native buffers are aligned to 64 bytes: one cache line, one Vector512.
    private const int BufferAlignment = 64;
    private int* _nodes;
    private byte* _counts;
    private int _poolCap;
    private int _poolUsed;
    private int _freeHead;
    private int _freeCount;

    private int _root;
    private int _height;
    private int _count;
    private int _nodeCount;

    // Whether an inverted rectangle (x0 > x1 or y0 > y1) was inserted since the tree was last
    // empty. Otherwise the root's boxes bound every coordinate in the tree (see Nearest).
    private bool _hasInverted;

    // Reusable scratch space for Nearest() (4-ary min-heap + result max-heap for k > 32).
    // Up to StackResultCap results are kept on the stack instead.
    private const int InitialPqCap = 256;
    private const int InitialResCap = 64;
    private const int StackResultCap = 32;
    private ulong* _pqKey;
    private int* _pqNode;
    private int _pqCap;
    private long* _resDist;
    private int* _resId;
    private int _resCap;

    public RTree( )
    {
        _root = -1;
        _freeHead = -1;
    }

    ~RTree( )
    {
        if ( _nodes != null )
        {
            NativeMemory.AlignedFree( _nodes );
            _nodes = null;
        }

        if ( _counts != null )
        {
            NativeMemory.AlignedFree( _counts );
            _counts = null;
        }

        if ( _pqKey != null )
        {
            NativeMemory.AlignedFree( _pqKey );
            _pqKey = null;
        }

        if ( _pqNode != null )
        {
            NativeMemory.AlignedFree( _pqNode );
            _pqNode = null;
        }

        if ( _resDist != null )
        {
            NativeMemory.AlignedFree( _resDist );
            _resDist = null;
        }

        if ( _resId != null )
        {
            NativeMemory.AlignedFree( _resId );
            _resId = null;
        }
    }

    public int Count => _count;
    public int Height( ) => _height;
    public int NodeCount( ) => _nodeCount;

    // --------------------------------------------------------- pool management

    // Grows the pool so that at least needed nodes are free (unused or on the free list).
    private void GrowPool( int needed )
    {
        long required = ( long ) _poolUsed - _freeCount + needed;
        if ( required > MaxNodes )
        {
            throw new InvalidOperationException( "The R-tree cannot hold more than 2^27 nodes." );
        }

        long newCap = _poolCap == 0 ? InitialPoolCap : 2L * _poolCap;
        while ( newCap < required )
        {
            newCap *= 2;
        }

        if ( newCap > MaxNodes )
        {
            newCap = MaxNodes;
        }

        _nodes = ( int* ) NativeMemory.AlignedRealloc( _nodes, checked(( nuint ) (( ulong ) newCap * NodeInts * sizeof( int ))), BufferAlignment );
        _counts = ( byte* ) NativeMemory.AlignedRealloc( _counts, ( nuint ) newCap, BufferAlignment );
        _poolCap = ( int ) newCap;
    }

    // Makes sure that needed nodes can be allocated without growing the pool. Inserts and
    // removes reserve what they may allocate before their first change, so that reaching
    // MaxNodes throws without corrupting the tree or losing entries.
    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    private void ReserveNodes( int needed )
    {
        if ( _poolCap - _poolUsed + _freeCount < needed )
        {
            GrowPool( needed );
        }
    }

    // The coordinate columns (x0, x1, y0, y1 at offsets 0, X1Offset, Y0Offset, Y1Offset) and
    // the ids of a node.
    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    private int* Rects( int node ) => _nodes + ( nint ) node * NodeInts;

    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    private int* Ids( int node ) => _nodes + ( nint ) node * NodeInts + IdsOffset;

    // mask restricted to the used slots of a node (the first count slots).
    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    private static uint UsedSlots( uint mask, int count ) =>
        Bmi2.IsSupported ? Bmi2.ZeroHighBits( mask, ( uint ) count ) : mask & ((1u << count) - 1);

    // The used slots of a node, as vector lanes (all ones).
    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    private Vector512<int> UsedLanes( int node ) =>
        Vector512.LessThan( Vector512<int>.Indices, Vector512.Create( ( int ) _counts[node] ) );

    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    private int AllocNode( )
    {
        int idx;
        if ( _freeHead >= 0 )
        {
            idx = _freeHead;
            _freeHead = Ids( idx )[0];
            _freeCount--;
        }
        else
        {
            if ( _poolUsed == _poolCap )
            {
                GrowPool( 1 );
            }

            idx = _poolUsed++;
        }

        _nodeCount++;
        InitNodeSentinels( idx );

        return idx;
    }

    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    private void FreeNode( int idx )
    {
        Ids( idx )[0] = _freeHead;
        _freeHead = idx;
        _freeCount++;
        _nodeCount--;
    }

    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    private void InitNodeSentinels( int idx )
    {
        int* p = Rects( idx );
        new Span<int>( p, M ).Fill( SentinelLo );
        new Span<int>( p + X1Offset, M ).Fill( SentinelHi );
        new Span<int>( p + Y0Offset, M ).Fill( SentinelLo );
        new Span<int>( p + Y1Offset, M ).Fill( SentinelHi );
        _counts[idx] = 0;
    }

    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    private void WriteSlot( int node, int slot, int x0, int y0, int x1, int y1, int data )
    {
        int* p = Rects( node ) + slot;
        p[0] = x0;
        p[X1Offset] = x1;
        p[Y0Offset] = y0;
        p[Y1Offset] = y1;
        Ids( node )[slot] = data;
    }

    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    private void RemoveSlot( int node, int slot )
    {
        int last = _counts[node] - 1;
        int* r = Rects( node );
        int* d = Ids( node );
        if ( slot != last )
        {
            r[slot] = r[last];
            r[slot + X1Offset] = r[last + X1Offset];
            r[slot + Y0Offset] = r[last + Y0Offset];
            r[slot + Y1Offset] = r[last + Y1Offset];
            d[slot] = d[last];
        }

        // The last slot is now unused: give it the empty sentinel box (its id stays stale).
        r[last] = SentinelLo;
        r[last + X1Offset] = SentinelHi;
        r[last + Y0Offset] = SentinelLo;
        r[last + Y1Offset] = SentinelHi;
        _counts[node] = ( byte ) last;
    }

    // The bounding box of a node's used slots (the node must not be empty).
    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    private void ComputeNodeBBox( int node, out int bx0, out int by0, out int bx1, out int by1 )
    {
        int* p = Rects( node );
        var used = UsedLanes( node );
        var high = Vector512.Create( int.MaxValue );
        var low = Vector512.Create( int.MinValue );

        bx0 = MinLane( Vector512.ConditionalSelect( used, Vector512.Load( p ), high ) );
        bx1 = MaxLane( Vector512.ConditionalSelect( used, Vector512.Load( p + X1Offset ), low ) );
        by0 = MinLane( Vector512.ConditionalSelect( used, Vector512.Load( p + Y0Offset ), high ) );
        by1 = MaxLane( Vector512.ConditionalSelect( used, Vector512.Load( p + Y1Offset ), low ) );
    }

    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    private static int MinLane( Vector512<int> v )
    {
        var lanes = Vector256.Min( v.GetLower( ), v.GetUpper( ) );
        var best = Vector128.Min( lanes.GetLower( ), lanes.GetUpper( ) );
        best = Vector128.Min( best, Vector128.Shuffle( best, Vector128.Create( 2, 3, 0, 1 ) ) );

        return Vector128.Min( best, Vector128.Shuffle( best, Vector128.Create( 1, 0, 3, 2 ) ) ).ToScalar( );
    }

    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    private static int MaxLane( Vector512<int> v )
    {
        var lanes = Vector256.Max( v.GetLower( ), v.GetUpper( ) );
        var best = Vector128.Max( lanes.GetLower( ), lanes.GetUpper( ) );
        best = Vector128.Max( best, Vector128.Shuffle( best, Vector128.Create( 2, 3, 0, 1 ) ) );

        return Vector128.Max( best, Vector128.Shuffle( best, Vector128.Create( 1, 0, 3, 2 ) ) ).ToScalar( );
    }

    // --------------------------------------------------------------- Insert

    // The child whose box needs the least enlargement to include the rectangle; ties go to
    // the smaller area, then to the lower slot. All 16 slots are evaluated at once and the
    // winner is found with reductions instead of a data-dependent branch per slot, which
    // mispredicted often. This is on the critical path of every level of an insert, so the
    // AVX-512 path multiplies even and odd slots separately (vpmuldq) instead of widening.
    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    private static int ChooseSubtree( int* r, int cnt, int x0, int y0, int x1, int y1 )
    {
        var bx0 = Vector512.Load( r );
        var bx1 = Vector512.Load( r + X1Offset );
        var by0 = Vector512.Load( r + Y0Offset );
        var by1 = Vector512.Load( r + Y1Offset );
        var w = bx1 - bx0;
        var h = by1 - by0;
        var uw = Vector512.Max( bx1, Vector512.Create( x1 ) ) - Vector512.Min( bx0, Vector512.Create( x0 ) );
        var uh = Vector512.Max( by1, Vector512.Create( y1 ) ) - Vector512.Min( by0, Vector512.Create( y0 ) );

        // Two halves of the 16 slots: A and B, with the slot number of each lane.
        Vector512<long> areaA, areaB, unionA, unionB, slotA, slotB;
        bool evenOdd = Avx512F.IsSupported && Bmi2.IsSupported;
        if ( evenOdd )
        {
            areaA = Avx512F.Multiply( w, h );
            areaB = Avx512F.Multiply( OddLanes( w ), OddLanes( h ) );
            unionA = Avx512F.Multiply( uw, uh );
            unionB = Avx512F.Multiply( OddLanes( uw ), OddLanes( uh ) );
            slotA = Vector512<long>.Indices << 1;
            slotB = slotA + Vector512<long>.One;
        }
        else
        {
            (areaA, areaB) = Areas( bx0, by0, bx1, by1 );
            var (uwA, uwB) = Vector512.Widen( uw );
            var (uhA, uhB) = Vector512.Widen( uh );
            unionA = uwA * uhA;
            unionB = uwB * uhB;
            slotA = Vector512<long>.Indices;
            slotB = slotA + Vector512.Create( 8L );
        }

        // Unused slots (sentinels) would have a negative enlargement: exclude them.
        var none = Vector512.Create( long.MaxValue );
        var vcnt = Vector512.Create( ( long ) cnt );
        var enlA = Vector512.ConditionalSelect( Vector512.LessThan( slotA, vcnt ), unionA - areaA, none );
        var enlB = Vector512.ConditionalSelect( Vector512.LessThan( slotB, vcnt ), unionB - areaB, none );

        var minEnl = BroadcastMin( Vector512.Min( enlA, enlB ) );
        var candA = Vector512.ConditionalSelect( Vector512.Equals( enlA, minEnl ), areaA, none );
        var candB = Vector512.ConditionalSelect( Vector512.Equals( enlB, minEnl ), areaB, none );
        var minArea = BroadcastMin( Vector512.Min( candA, candB ) );
        uint winA = ( uint ) Vector512.Equals( candA, minArea ).ExtractMostSignificantBits( );
        uint winB = ( uint ) Vector512.Equals( candB, minArea ).ExtractMostSignificantBits( );

        // Back to slot order: in the even/odd layout A holds the even slots and B the odd ones.
        uint win = evenOdd
            ? Bmi2.ParallelBitDeposit( winA, 0x5555 ) | Bmi2.ParallelBitDeposit( winB, 0xAAAA )
            : winA | (winB << 8);

        Debug.Assert( win != 0, "an internal node has at least one child" );

        return BitOperations.TrailingZeroCount( win );
    }

    // The odd 32-bit lanes moved into the even ones (for vpmuldq).
    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    private static Vector512<int> OddLanes( Vector512<int> v )
    {
        return Vector512.ShiftRightLogical( v.AsInt64( ), 32 ).AsInt32( );
    }

    // The smallest lane of v in every lane (vector reductions; a scalar Math.Min would
    // become a data-dependent branch inside the loops that use this).
    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    private static Vector512<long> BroadcastMin( Vector512<long> v )
    {
        // Butterfly: every lane ends up with the minimum, so no broadcast is needed.
        v = Vector512.Min( v, Vector512.Shuffle( v, Vector512.Create( 4L, 5, 6, 7, 0, 1, 2, 3 ) ) );
        v = Vector512.Min( v, Vector512.Shuffle( v, Vector512.Create( 2L, 3, 0, 1, 6, 7, 4, 5 ) ) );

        return Vector512.Min( v, Vector512.Shuffle( v, Vector512.Create( 1L, 0, 3, 2, 5, 4, 7, 6 ) ) );
    }

    // Grows one slot's box to include the rectangle. Each column is rewritten with only that
    // lane changed, so no branch depends on which edges grow.
    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    private static void ExpandSlot( int* p, int slot, int x0, int y0, int x1, int y1 )
    {
        var lane = Vector512.Equals( Vector512<int>.Indices, Vector512.Create( slot ) );

        var c = Vector512.Load( p );
        Vector512.ConditionalSelect( lane, Vector512.Min( c, Vector512.Create( x0 ) ), c ).Store( p );

        c = Vector512.Load( p + X1Offset );
        Vector512.ConditionalSelect( lane, Vector512.Max( c, Vector512.Create( x1 ) ), c ).Store( p + X1Offset );

        c = Vector512.Load( p + Y0Offset );
        Vector512.ConditionalSelect( lane, Vector512.Min( c, Vector512.Create( y0 ) ), c ).Store( p + Y0Offset );

        c = Vector512.Load( p + Y1Offset );
        Vector512.ConditionalSelect( lane, Vector512.Max( c, Vector512.Create( y1 ) ), c ).Store( p + Y1Offset );
    }

    public void Insert( int x0, int y0, int x1, int y1, int id )
    {
        if ( x0 > x1 | y0 > y1 )
        {
            _hasInverted = true;
        }

        if ( _root < 0 )
        {
            int root = AllocNode( );
            WriteSlot( root, 0, x0, y0, x1, y1, id );
            _counts[root] = 1;
            _root = root;
            _height = 1;
            _count = 1;
        }
        else
        {
            InsertAtLevel( x0, y0, x1, y1, id, 0 );
            _count++;
        }

        // The native buffers are freed by the finalizer: keep this alive until they are no
        // longer used (here and in every public method that uses them).
        GC.KeepAlive( this );
    }

    private void InsertAtLevel( int x0, int y0, int x1, int y1, int data, int targetLevel )
    {
        int* pathNode = stackalloc int[MaxHeight];
        int* pathSlot = stackalloc int[MaxHeight];

        // Descend to the target level, recording the path.
        int cur = _root;
        int level = _height - 1;
        while ( level > targetLevel )
        {
            int* r = Rects( cur );
            int* d = Ids( cur );
            int bestIdx = ChooseSubtree( r, _counts[cur], x0, y0, x1, y1 );

            pathNode[level] = cur;
            pathSlot[level] = bestIdx;

            // Eagerly expand bounding box on the way down.
            // If no split occurs (the common case), AdjustTree does zero work.
            // If a split occurs, AdjustTree overwrites the split node's slot with exact bbox;
            // once splitting stops, all ancestors above already hold the exact union bbox.
            ExpandSlot( r, bestIdx, x0, y0, x1, y1 );

            cur = d[bestIdx];
            level--;
        }

        int curCnt = _counts[cur];
        if ( curCnt < M )
        {
            WriteSlot( cur, curCnt, x0, y0, x1, y1, data );
            _counts[cur] = ( byte ) (curCnt + 1);

            return;
        }

        // Node overflow: quadratic split and propagate upward. It allocates at most one node per
        // level plus a new root. The boxes on the path may already have grown, but they still
        // contain their subtrees, so if ReserveNodes throws the tree is valid (just without the
        // new entry).
        ReserveNodes( _height + 1 );

        int newNode = SplitNode( cur, x0, y0, x1, y1, data,
            out int lx0, out int ly0, out int lx1, out int ly1,
            out int rx0, out int ry0, out int rx1, out int ry1 );

        int curLevel = targetLevel;
        while ( true )
        {
            // The root split: a new root holds the two halves.
            if ( curLevel == _height - 1 )
            {
                int newRoot = AllocNode( );
                WriteSlot( newRoot, 0, lx0, ly0, lx1, ly1, cur );
                WriteSlot( newRoot, 1, rx0, ry0, rx1, ry1, newNode );
                _counts[newRoot] = 2;
                _root = newRoot;
                _height++;
                Debug.Assert( _height <= MaxHeight );

                return;
            }

            int parent = pathNode[curLevel + 1];
            int slot = pathSlot[curLevel + 1];

            // The split node's slot in the parent gets the first half's box.
            int* pp = Rects( parent ) + slot;
            pp[0] = lx0;
            pp[X1Offset] = lx1;
            pp[Y0Offset] = ly0;
            pp[Y1Offset] = ly1;

            // The new node goes into the parent, which splits in turn when it is full.
            int pCnt = _counts[parent];
            if ( pCnt < M )
            {
                WriteSlot( parent, pCnt, rx0, ry0, rx1, ry1, newNode );
                _counts[parent] = ( byte ) (pCnt + 1);

                return;
            }

            newNode = SplitNode( parent, rx0, ry0, rx1, ry1, newNode,
                out lx0, out ly0, out lx1, out ly1,
                out rx0, out ry0, out rx1, out ry1 );

            cur = parent;
            curLevel++;
        }
    }

    // 64-bit areas (x1 - x0) * (y1 - y0) of 16 boxes, as lanes 0-7 and 8-15.
    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    private static (Vector512<long> Lo, Vector512<long> Hi) Areas(
        Vector512<int> x0, Vector512<int> y0, Vector512<int> x1, Vector512<int> y1 )
    {
        var (wLo, wHi) = Vector512.Widen( x1 - x0 );
        var (hLo, hHi) = Vector512.Widen( y1 - y0 );

        return (wLo * hLo, wHi * hHi);
    }

    // Areas of the unions of 16 boxes with the box (bx0, by0, bx1, by1).
    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    private static (Vector512<long> Lo, Vector512<long> Hi) UnionAreas(
        Vector512<int> x0, Vector512<int> y0, Vector512<int> x1, Vector512<int> y1,
        int bx0, int by0, int bx1, int by1 )
    {
        return Areas( Vector512.Min( x0, Vector512.Create( bx0 ) ), Vector512.Min( y0, Vector512.Create( by0 ) ),
            Vector512.Max( x1, Vector512.Create( bx1 ) ), Vector512.Max( y1, Vector512.Create( by1 ) ) );
    }

    // The largest lane of v in every lane (see BroadcastMin).
    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    private static Vector512<long> BroadcastMax( Vector512<long> v )
    {
        v = Vector512.Max( v, Vector512.Shuffle( v, Vector512.Create( 4L, 5, 6, 7, 0, 1, 2, 3 ) ) );
        v = Vector512.Max( v, Vector512.Shuffle( v, Vector512.Create( 2L, 3, 0, 1, 6, 7, 4, 5 ) ) );

        return Vector512.Max( v, Vector512.Shuffle( v, Vector512.Create( 1L, 0, 3, 2, 5, 4, 7, 6 ) ) );
    }

    // The sign bits of lanes 0-7 (lo) and 8-15 (hi) as one 16-bit mask.
    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    private static uint Bits( Vector512<long> lo, Vector512<long> hi )
    {
        return ( uint ) lo.ExtractMostSignificantBits( ) | (( uint ) hi.ExtractMostSignificantBits( ) << 8);
    }

    // The union of two boxes stored as (x0, y0, x1, y1).
    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    private static Vector128<int> Union( Vector128<int> a, Vector128<int> b )
    {
        return Vector128.ConditionalSelect( Vector128.Create( -1, -1, 0, 0 ), Vector128.Min( a, b ), Vector128.Max( a, b ) );
    }

    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    private static long BoxArea( Vector128<int> b )
    {
        return ( long ) (b.GetElement( 2 ) - b.GetElement( 0 )) * (b.GetElement( 3 ) - b.GetElement( 1 ));
    }

    // Guttman's quadratic split of a full node plus one entry. It makes the same groups, in
    // the same order and with the same tie-breaks, as the scalar algorithm (seed pairs in index
    // order, PickNext over the remaining entries in swap-remove order), but without
    // data-dependent branches: those mispredicted many times per split.
    private int SplitNode(
        int node, int addX0, int addY0, int addX1, int addY1, int addData,
        out int g1x0, out int g1y0, out int g1x1, out int g1y1,
        out int g2x0, out int g2y0, out int g2x1, out int g2y1 )
    {
        int* nr = Rects( node );
        int* nd = Ids( node );
        var ex0 = Vector512.Load( nr );
        var ex1 = Vector512.Load( nr + X1Offset );
        var ey0 = Vector512.Load( nr + Y0Offset );
        var ey1 = Vector512.Load( nr + Y1Offset );
        var eid = Vector512.Load( nd );
        var (areaLo, areaHi) = Areas( ex0, ey0, ex1, ey1 );
        long addArea = ( long ) (addX1 - addX0) * (addY1 - addY0);
        var laneLo = Vector512<long>.Indices;
        var laneHi = laneLo + Vector512.Create( 8L );

        // 1. PickSeeds: the pair i < j maximizing area(union) - area(i) - area(j), the first
        // pair in index order on ties. Lane j keeps the best value of column j and the first i
        // reaching it; the pairs (i, 16) with the added entry are one more vector over i.
        var bestLo = Vector512.Create( long.MinValue );
        var bestHi = bestLo;
        var bestILo = Vector512<long>.Zero;
        var bestIHi = bestILo;
        for ( int i = 0; i < M - 1; i++ )
        {
            int ix0 = nr[i], ix1 = nr[i + X1Offset], iy0 = nr[i + Y0Offset], iy1 = nr[i + Y1Offset];
            var (uLo, uHi) = UnionAreas( ex0, ey0, ex1, ey1, ix0, iy0, ix1, iy1 );
            var ia = Vector512.Create( ( long ) (ix1 - ix0) * (iy1 - iy0) );
            var dLo = uLo - areaLo - ia;
            var dHi = uHi - areaHi - ia;
            var vi = Vector512.Create( ( long ) i );
            var upLo = Vector512.GreaterThan( dLo, bestLo ) & Vector512.GreaterThan( laneLo, vi );
            var upHi = Vector512.GreaterThan( dHi, bestHi ) & Vector512.GreaterThan( laneHi, vi );
            bestLo = Vector512.ConditionalSelect( upLo, dLo, bestLo );
            bestHi = Vector512.ConditionalSelect( upHi, dHi, bestHi );
            bestILo = Vector512.ConditionalSelect( upLo, vi, bestILo );
            bestIHi = Vector512.ConditionalSelect( upHi, vi, bestIHi );
        }

        // The pairs (i, 16) with the added entry.
        var (aLo, aHi) = UnionAreas( ex0, ey0, ex1, ey1, addX0, addY0, addX1, addY1 );
        var addA = Vector512.Create( addArea );
        var lastLo = aLo - areaLo - addA;
        var lastHi = aHi - areaHi - addA;

        var top = BroadcastMax( Vector512.Max( Vector512.Max( bestLo, bestHi ), Vector512.Max( lastLo, lastHi ) ) );
        var none = Vector512.Create( long.MaxValue );
        var sixteen = Vector512.Create( 16L );

        // Pairs reaching the maximum, as i * 32 + j: the smallest is the first in index order.
        var pairs = Vector512.Min(
            Vector512.Min( Vector512.ConditionalSelect( Vector512.Equals( bestLo, top ), (bestILo << 5) + laneLo, none ),
                          Vector512.ConditionalSelect( Vector512.Equals( bestHi, top ), (bestIHi << 5) + laneHi, none ) ),
            Vector512.Min( Vector512.ConditionalSelect( Vector512.Equals( lastLo, top ), (laneLo << 5) + sixteen, none ),
                          Vector512.ConditionalSelect( Vector512.Equals( lastHi, top ), (laneHi << 5) + sixteen, none ) ) );

        int firstPair = ( int ) BroadcastMin( pairs ).ToScalar( );
        int seed1 = firstPair >> 5;
        int seed2 = firstPair & 31;

        // The groups start with the seeds (seed1 < seed2, so seed1 is a node entry).
        var box1 = Vector128.Create( nr[seed1], nr[seed1 + Y0Offset], nr[seed1 + X1Offset], nr[seed1 + Y1Offset] );
        int id1 = nd[seed1];
        var addBox = Vector128.Create( addX0, addY0, addX1, addY1 );
        var box2 = addBox;
        int id2 = addData;
        if ( seed2 < M )
        {
            box2 = Vector128.Create( nr[seed2], nr[seed2 + Y0Offset], nr[seed2 + X1Offset], nr[seed2 + Y1Offset] );
            id2 = nd[seed2];
        }

        // The other 15 entries keep their lanes, except that the added entry takes the lane of
        // seed2 when that seed is a node entry; seed1's lane stays unused. pos is an entry's
        // index in the scalar algorithm's list of remaining entries: the 17 entries in index
        // order without the two seeds (0..14), so the added entry (index 16) is always last
        // (LastPos). Assigned marks entries already in a group. Example: seeds 3 and 9 give
        // lanes 0-2 pos 0-2, lanes 4-8 pos 3-7, lanes 10-15 pos 8-13, and the added entry,
        // which takes lane 9, pos 14; lane 3 is Assigned.
        const long LastPos = 14;
        const long Assigned = 99; // any value above LastPos
        var put = Vector512.Equals( Vector512<int>.Indices, Vector512.Create( seed2 ) );
        var rx0 = Vector512.ConditionalSelect( put, Vector512.Create( addX0 ), ex0 );
        var rx1 = Vector512.ConditionalSelect( put, Vector512.Create( addX1 ), ex1 );
        var ry0 = Vector512.ConditionalSelect( put, Vector512.Create( addY0 ), ey0 );
        var ry1 = Vector512.ConditionalSelect( put, Vector512.Create( addY1 ), ey1 );
        var rid = Vector512.ConditionalSelect( put, Vector512.Create( addData ), eid );

        // A copy of the remaining entries for reads by lane: x0, y0, x1, y1 (box order), then the ids.
        int* rem = stackalloc int[5 * M];
        rx0.Store( rem );
        ry0.Store( rem + M );
        rx1.Store( rem + 2 * M );
        ry1.Store( rem + 3 * M );
        rid.Store( rem + 4 * M );

        var vs1 = Vector512.Create( ( long ) seed1 );
        var vs2 = Vector512.Create( ( long ) seed2 );
        var put2Lo = Vector512.Equals( laneLo, vs2 );
        var put2Hi = Vector512.Equals( laneHi, vs2 );
        // GreaterThan is all ones (-1) where true.
        var posLo = laneLo + Vector512.GreaterThan( laneLo, vs1 ).AsInt64( ) + Vector512.GreaterThan( laneLo, vs2 ).AsInt64( );
        var posHi = laneHi + Vector512.GreaterThan( laneHi, vs1 ).AsInt64( ) + Vector512.GreaterThan( laneHi, vs2 ).AsInt64( );
        posLo = Vector512.ConditionalSelect( put2Lo, Vector512.Create( LastPos ), posLo );
        posHi = Vector512.ConditionalSelect( put2Hi, Vector512.Create( LastPos ), posHi );
        posLo = Vector512.ConditionalSelect( Vector512.Equals( laneLo, vs1 ), Vector512.Create( Assigned ), posLo );
        posHi = Vector512.ConditionalSelect( Vector512.Equals( laneHi, vs1 ), Vector512.Create( Assigned ), posHi );

        // The first group goes back into the node, which is cleared; the second into a new node.
        int newNode = AllocNode( );
        InitNodeSentinels( node );
        int* n1r = Rects( node );
        int* n1d = Ids( node );
        int* n2r = Rects( newNode );
        int* n2d = Ids( newNode );
        nint rectStride = ( nint ) (n2r - n1r);
        nint dataStride = ( nint ) (n2d - n1d);

        // Group state indexed by group (0 or 1), so that adding to either group is the same code.
        Vector128<int>* box = stackalloc Vector128<int>[2];
        long* area = stackalloc long[2];
        int* cnt = stackalloc int[2];
        box[0] = box1;
        box[1] = box2;
        area[0] = BoxArea( box1 );
        area[1] = BoxArea( box2 );
        cnt[0] = 1;
        cnt[1] = 1;

        // Each group starts with its seed.
        n1r[0] = box1.GetElement( 0 );
        n1r[Y0Offset] = box1.GetElement( 1 );
        n1r[X1Offset] = box1.GetElement( 2 );
        n1r[Y1Offset] = box1.GetElement( 3 );
        n1d[0] = id1;
        n2r[0] = box2.GetElement( 0 );
        n2r[Y0Offset] = box2.GetElement( 1 );
        n2r[X1Offset] = box2.GetElement( 2 );
        n2r[Y1Offset] = box2.GetElement( 3 );
        n2d[0] = id2;

        // Enlargement of each group's box by each remaining entry.
        var (u1Lo, u1Hi) = UnionAreas( rx0, ry0, rx1, ry1, box1.GetElement( 0 ), box1.GetElement( 1 ), box1.GetElement( 2 ), box1.GetElement( 3 ) );
        var (u2Lo, u2Hi) = UnionAreas( rx0, ry0, rx1, ry1, box2.GetElement( 0 ), box2.GetElement( 1 ), box2.GetElement( 2 ), box2.GetElement( 3 ) );
        var d1Lo = u1Lo - Vector512.Create( area[0] );
        var d1Hi = u1Hi - Vector512.Create( area[0] );
        var d2Lo = u2Lo - Vector512.Create( area[1] );
        var d2Hi = u2Hi - Vector512.Create( area[1] );

        // 2. PickNext.
        var fifteen = Vector512.Create( LastPos + 1 );
        int remCnt = 15;
        while ( remCnt > 0 )
        {
            int forced = cnt[0] + remCnt == MinFill ? 0 : cnt[1] + remCnt == MinFill ? 1 : -1;
            if ( forced >= 0 )
            {
                // The group needs all remaining entries to reach MinFill: append them in list order.
                int* gr = n1r + forced * rectStride;
                int* gd = n1d + forced * dataStride;
                int c = cnt[forced];
                var b = box[forced];
                for ( int k = 0; k < remCnt; k++ )
                {
                    var vk = Vector512.Create( ( long ) k );
                    uint atK = Bits( Vector512.Equals( posLo, vk ), Vector512.Equals( posHi, vk ) );
                    Debug.Assert( atK != 0, "list positions 0 .. remCnt - 1 are all in use" );
                    int lane = BitOperations.TrailingZeroCount( atK );

                    var e = Vector128.Create( rem[lane], rem[lane + M], rem[lane + 2 * M], rem[lane + 3 * M] );
                    gr[c] = e.GetElement( 0 );
                    gr[c + Y0Offset] = e.GetElement( 1 );
                    gr[c + X1Offset] = e.GetElement( 2 );
                    gr[c + Y1Offset] = e.GetElement( 3 );
                    gd[c] = rem[lane + 4 * M];
                    c++;
                    b = Union( b, e );
                }

                cnt[forced] = c;
                box[forced] = b;
                break;
            }

            // The entry with the largest |d1 - d2|; on ties the first in list order. One reduction
            // over keys (diff << PosBits) | (15 - pos): the largest key has the largest diff and,
            // among equal diffs, the smallest pos. Example: diffs 7 at pos 2 and 7 at pos 5 give
            // keys 7 * 16 + 13 = 125 and 7 * 16 + 10 = 122, so pos 2 wins. diff saturates at
            // 2^59 - 1 so that the shift cannot overflow (only reached for boxes wider than about
            // 2^29, where ties may then be broken differently; the tree stays valid). Assigned
            // entries get key -1.
            const int PosBits = 4;
            var maxD = Vector512.Create( (1L << (63 - PosBits)) - 1 );
            var keyLo = (Vector512.Min( Vector512.Abs( d1Lo - d2Lo ), maxD ) << PosBits) | (fifteen - posLo);
            var keyHi = (Vector512.Min( Vector512.Abs( d1Hi - d2Hi ), maxD ) << PosBits) | (fifteen - posHi);
            keyLo = Vector512.ConditionalSelect( Vector512.LessThan( posLo, fifteen ), keyLo, Vector512.Create( -1L ) );
            keyHi = Vector512.ConditionalSelect( Vector512.LessThan( posHi, fifteen ), keyHi, Vector512.Create( -1L ) );

            var best = BroadcastMax( Vector512.Max( keyLo, keyHi ) );
            var firstPos = fifteen - (best & fifteen);
            uint bestLanes = Bits( Vector512.Equals( keyLo, best ), Vector512.Equals( keyHi, best ) );
            Debug.Assert( bestLanes != 0, "an entry remains while remCnt > 0" );
            int pick = BitOperations.TrailingZeroCount( bestLanes );

            // Group 1 if its enlargement is smaller; on ties the smaller area, then the smaller count.
            bool tieToFirst = (area[0] < area[1]) | ((area[0] == area[1]) & (cnt[0] <= cnt[1]));
            var tieMask = Vector512.Create( tieToFirst ? -1L : 0L );
            uint toFirst = Bits( Vector512.LessThan( d1Lo, d2Lo ) | (Vector512.Equals( d1Lo, d2Lo ) & tieMask),
                                Vector512.LessThan( d1Hi, d2Hi ) | (Vector512.Equals( d1Hi, d2Hi ) & tieMask) );
            int g = ( int ) (((toFirst >> pick) & 1) ^ 1);

            // Append the picked entry to group g and grow the group's box.
            var entry = Vector128.Create( rem[pick], rem[pick + M], rem[pick + 2 * M], rem[pick + 3 * M] );
            int* r = n1r + g * rectStride;
            int slot = cnt[g];
            r[slot] = entry.GetElement( 0 );
            r[slot + Y0Offset] = entry.GetElement( 1 );
            r[slot + X1Offset] = entry.GetElement( 2 );
            r[slot + Y1Offset] = entry.GetElement( 3 );
            n1d[g * dataStride + slot] = rem[pick + 4 * M];
            cnt[g] = slot + 1;

            var nb = Union( box[g], entry );
            long na = BoxArea( nb );
            box[g] = nb;
            area[g] = na;

            // Refresh the enlargements of the group that grew.
            var (uLo, uHi) = UnionAreas( rx0, ry0, rx1, ry1, nb.GetElement( 0 ), nb.GetElement( 1 ), nb.GetElement( 2 ), nb.GetElement( 3 ) );
            var vna = Vector512.Create( na );
            // All ones when the entry went to the first group (g == 0).
            var first = Vector512.Create( ( long ) g - 1 );
            d1Lo = Vector512.ConditionalSelect( first, uLo - vna, d1Lo );
            d1Hi = Vector512.ConditionalSelect( first, uHi - vna, d1Hi );
            d2Lo = Vector512.ConditionalSelect( first, d2Lo, uLo - vna );
            d2Hi = Vector512.ConditionalSelect( first, d2Hi, uHi - vna );

            // Swap-remove: the last entry of the list takes the picked entry's place.
            remCnt--;
            var vLast = Vector512.Create( ( long ) remCnt );
            var vPicked = Vector512.Create( firstPos.ToScalar( ) );
            posLo = Vector512.ConditionalSelect( Vector512.Equals( posLo, vLast ), vPicked, posLo );
            posHi = Vector512.ConditionalSelect( Vector512.Equals( posHi, vLast ), vPicked, posHi );
            var vPick = Vector512.Create( ( long ) pick );
            posLo = Vector512.ConditionalSelect( Vector512.Equals( laneLo, vPick ), Vector512.Create( Assigned ), posLo );
            posHi = Vector512.ConditionalSelect( Vector512.Equals( laneHi, vPick ), Vector512.Create( Assigned ), posHi );
        }

        var f = box[0];
        var s = box[1];
        g1x0 = f.GetElement( 0 );
        g1y0 = f.GetElement( 1 );
        g1x1 = f.GetElement( 2 );
        g1y1 = f.GetElement( 3 );
        g2x0 = s.GetElement( 0 );
        g2y0 = s.GetElement( 1 );
        g2x1 = s.GetElement( 2 );
        g2y1 = s.GetElement( 3 );

        _counts[node] = ( byte ) cnt[0];
        _counts[newNode] = ( byte ) cnt[1];

        return newNode;
    }

    // --------------------------------------------------------------- Remove

    public bool Remove( int x0, int y0, int x1, int y1, int id )
    {
        if ( _root < 0 )
        {
            return false;
        }

        int* pathNode = stackalloc int[MaxHeight];
        int* pathSlot = stackalloc int[MaxHeight];
        if ( !FindLeaf( x0, y0, x1, y1, id, pathNode, pathSlot, out int foundSlot ) )
        {
            GC.KeepAlive( this ); // see Insert

            return false;
        }

        // Condensation (below) detaches nodes that fall below MinFill and reinserts their
        // entries, which can split nodes. Count those entries now and reserve the nodes the
        // reinsertions may need before the first change, so that reaching MaxNodes throws with
        // the tree unchanged instead of losing detached entries. r reinsertions, each
        // allocating at most (height + 1) nodes while the height grows by at most one each,
        // need at most (r + 1) * (height + r + 1).
        int leaf = pathNode[0];
        if ( _counts[leaf] <= MinFill )
        {
            int reinserted = 0;
            int left = _counts[leaf] - 1;
            for ( int level = 0; level < _height - 1 && left < MinFill; level++ )
            {
                reinserted += left;
                left = _counts[pathNode[level + 1]] - 1;
            }

            if ( reinserted > 0 )
            {
                ReserveNodes( (reinserted + 1) * (_height + reinserted + 1) );
            }
        }

        _count--;
        RemoveSlot( leaf, foundSlot );

        // Special case: root is a leaf.
        if ( _height == 1 )
        {
            if ( _counts[leaf] == 0 )
            {
                _root = -1;
                _height = 0;
                _nodeCount = 0;
                _poolUsed = 0;
                _freeHead = -1;
                _freeCount = 0;
                _hasInverted = false;
            }

            goto Done;
        }

        // CondenseTree: walk from leaf up to root's children.
        int* elimNode = stackalloc int[MaxHeight];
        int* elimLevel = stackalloc int[MaxHeight];
        int elimCount = 0;

        // Track the removed/shrunk rectangle to skip recomputing unchanged parent MBRs.
        int modX0 = x0, modY0 = y0, modX1 = x1, modY1 = y1;
        bool checkBoundary = true;

        int cur = leaf;
        for ( int level = 0; level < _height - 1; level++ )
        {
            int parent = pathNode[level + 1];
            int slot = pathSlot[level + 1];
            int* pp = Rects( parent ) + slot;
            int ox0 = pp[0], ox1 = pp[X1Offset], oy0 = pp[Y0Offset], oy1 = pp[Y1Offset];

            if ( _counts[cur] < MinFill )
            {
                // Eliminate underflowing node from parent and set it aside.
                elimNode[elimCount] = cur;
                elimLevel[elimCount] = level;
                elimCount++;

                RemoveSlot( parent, slot );

                // Check whether removed child's MBR touched parent's MBR on the next level up.
                modX0 = ox0;
                modY0 = oy0;
                modX1 = ox1;
                modY1 = oy1;
                checkBoundary = true;
            }
            else
            {
                // Node did not underflow: tighten its MBR in parent if it could have shrunk.
                if ( checkBoundary && modX0 > ox0 && modX1 < ox1 && modY0 > oy0 && modY1 < oy1 )
                {
                    // Strictly interior change: MBR of cur and all ancestors cannot shrink.
                    break;
                }

                ComputeNodeBBox( cur, out int nx0, out int ny0, out int nx1, out int ny1 );
                if ( nx0 == ox0 && nx1 == ox1 && ny0 == oy0 && ny1 == oy1 )
                {
                    // MBR unchanged: no ancestor can change either.
                    break;
                }

                pp[0] = nx0;
                pp[X1Offset] = nx1;
                pp[Y0Offset] = ny0;
                pp[Y1Offset] = ny1;

                // Only edges that actually shrank can shrink the parent's MBR.
                modX0 = nx0 > ox0 ? ox0 : (ox0 + 1);
                modX1 = nx1 < ox1 ? ox1 : (ox1 - 1);
                modY0 = ny0 > oy0 ? oy0 : (oy0 + 1);
                modY1 = ny1 < oy1 ? oy1 : (oy1 - 1);
                checkBoundary = true;
            }

            cur = parent;
        }

        // Reinsert all set-aside entries at their original levels (higher levels first).
        if ( elimCount > 0 )
        {
            // An eliminated node holds fewer than MinFill entries.
            int* ex0 = stackalloc int[MinFill];
            int* ey0 = stackalloc int[MinFill];
            int* ex1 = stackalloc int[MinFill];
            int* ey1 = stackalloc int[MinFill];
            int* edata = stackalloc int[MinFill];

            for ( int e = elimCount - 1; e >= 0; e-- )
            {
                int en = elimNode[e];
                int el = elimLevel[e];
                int ec = _counts[en];
                int* er = Rects( en );
                int* ed = Ids( en );

                // Copy the entries out first: once the node is freed, a reinsertion may reuse it.
                for ( int i = 0; i < ec; i++ )
                {
                    ex0[i] = er[i];
                    ex1[i] = er[i + X1Offset];
                    ey0[i] = er[i + Y0Offset];
                    ey1[i] = er[i + Y1Offset];
                    edata[i] = ed[i];
                }

                FreeNode( en );

                for ( int i = 0; i < ec; i++ )
                {
                    InsertAtLevel( ex0[i], ey0[i], ex1[i], ey1[i], edata[i], el );
                }
            }
        }

        // Shrink tree if root is an internal node with only one child.
        while ( _height > 1 && _counts[_root] == 1 )
        {
            int oldRoot = _root;
            _root = Ids( oldRoot )[0];
            FreeNode( oldRoot );
            _height--;
        }

    Done:
        GC.KeepAlive( this );

        return true;
    }

    // Depth-first search for the leaf slot holding exactly this rectangle and id. Fills
    // pathNode/pathSlot from the leaf (level 0) up to the root. Iterative, so the scan of each
    // node keeps its state in registers.
    private bool FindLeaf( int rx0, int ry0, int rx1, int ry1, int id,
        int* pathNode, int* pathSlot, out int foundSlot )
    {
        int top = _height - 1;
        var vx0 = Vector512.Create( rx0 );
        var vx1 = Vector512.Create( rx1 );
        var vy0 = Vector512.Create( ry0 );
        var vy1 = Vector512.Create( ry1 );
        var vid = Vector512.Create( id );

        if ( top == 0 )
        {
            foundSlot = LeafMatch( _root, vx0, vy0, vx1, vy1, vid );
            pathNode[0] = _root;

            return foundSlot >= 0;
        }

        // pending[level]: children of pathNode[level] that contain the rectangle, not yet visited.
        uint* pending = stackalloc uint[MaxHeight];
        int level = top;
        pathNode[level] = _root;
        pending[level] = UsedSlots( ContainMask( Rects( _root ), vx0, vy0, vx1, vy1 ), _counts[_root] );

        while ( true )
        {
            uint m = pending[level];
            if ( m == 0 )
            {
                // Nothing left to visit at this level: go back up.
                if ( ++level > top )
                {
                    break;
                }

                continue;
            }

            int slot = BitOperations.TrailingZeroCount( m );
            pending[level] = m & (m - 1);
            pathSlot[level] = slot;
            int child = Ids( pathNode[level] )[slot];
            if ( level == 1 )
            {
                int found = LeafMatch( child, vx0, vy0, vx1, vy1, vid );
                if ( found >= 0 )
                {
                    pathNode[0] = child;
                    foundSlot = found;

                    return true;
                }
            }
            else
            {
                level--;
                pathNode[level] = child;
                pending[level] = UsedSlots( ContainMask( Rects( child ), vx0, vy0, vx1, vy1 ), _counts[child] );
            }
        }

        foundSlot = -1;

        return false;
    }

    // Slots whose box contains the rectangle. The caller masks out unused slots: an inverted
    // rectangle would be "contained" by their sentinel boxes.
    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    private static uint ContainMask( int* p, Vector512<int> x0, Vector512<int> y0, Vector512<int> x1, Vector512<int> y1 )
    {
        var cont = Vector512.LessThanOrEqual( Vector512.Load( p ), x0 )
                 & Vector512.GreaterThanOrEqual( Vector512.Load( p + X1Offset ), x1 )
                 & Vector512.LessThanOrEqual( Vector512.Load( p + Y0Offset ), y0 )
                 & Vector512.GreaterThanOrEqual( Vector512.Load( p + Y1Offset ), y1 );

        return ( uint ) cont.ExtractMostSignificantBits( );
    }

    // The slot of a leaf holding exactly this entry, or -1. Ids are compared first, so the
    // leaf's boxes are only read for a matching id.
    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    private int LeafMatch( int leaf, Vector512<int> x0, Vector512<int> y0, Vector512<int> x1, Vector512<int> y1, Vector512<int> id )
    {
        uint m = UsedSlots( ( uint ) Vector512.Equals( Vector512.Load( Ids( leaf ) ), id ).ExtractMostSignificantBits( ), _counts[leaf] );
        if ( m == 0 )
        {
            return -1;
        }

        int* p = Rects( leaf );
        m &= ( uint ) (Vector512.Equals( Vector512.Load( p ), x0 )
                  & Vector512.Equals( Vector512.Load( p + X1Offset ), x1 )
                  & Vector512.Equals( Vector512.Load( p + Y0Offset ), y0 )
                  & Vector512.Equals( Vector512.Load( p + Y1Offset ), y1 )).ExtractMostSignificantBits( );

        return m == 0 ? -1 : BitOperations.TrailingZeroCount( m );
    }

    // --------------------------------------------------------------- Search

    // Lanes (all ones) whose slot intersects the query. All 16 slots are tested at once; the
    // callers mask out unused slots (a very wide or inverted query can match their sentinels).
    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    private static Vector512<int> Intersects(
        int* p, Vector512<int> x0, Vector512<int> y0, Vector512<int> x1, Vector512<int> y1 )
    {
        return Vector512.LessThanOrEqual( Vector512.Load( p ), x1 )
             & Vector512.GreaterThanOrEqual( Vector512.Load( p + X1Offset ), x0 )
             & Vector512.LessThanOrEqual( Vector512.Load( p + Y0Offset ), y1 )
             & Vector512.GreaterThanOrEqual( Vector512.Load( p + Y1Offset ), y0 );
    }

    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    private static uint IntersectMask(
        int* p, Vector512<int> x0, Vector512<int> y0, Vector512<int> x1, Vector512<int> y1 )
    {
        return ( uint ) Intersects( p, x0, y0, x1, y1 ).ExtractMostSignificantBits( );
    }

    // Bit i is set when slot i lies inside the query (only meaningful for used slots that
    // intersect it; callers AND it with such a mask).
    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    private static uint InsideMask(
        int* p, Vector512<int> x0, Vector512<int> y0, Vector512<int> x1, Vector512<int> y1 )
    {
        var inside = Vector512.GreaterThanOrEqual( Vector512.Load( p ), x0 )
                   & Vector512.LessThanOrEqual( Vector512.Load( p + X1Offset ), x1 )
                   & Vector512.GreaterThanOrEqual( Vector512.Load( p + Y0Offset ), y0 )
                   & Vector512.LessThanOrEqual( Vector512.Load( p + Y1Offset ), y1 );

        return ( uint ) inside.ExtractMostSignificantBits( );
    }

    // Appends the ids in the selected lanes of a leaf, in slot order, writing only while the
    // output has room (cap must not exceed the buffer); total counts them all. With AVX-512 the
    // ids are packed with a register compress and written with one masked store of exactly
    // min(matches, room) lanes, so there is no loop per match and nothing is written past the
    // last reported id.
    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    private static void AppendIds( int* ids, Vector512<int> lanes, int* pOut, int cap, ref int total )
    {
        uint mask = ( uint ) lanes.ExtractMostSignificantBits( );
        int t = total;
        int avail = cap - t;
        int n = BitOperations.PopCount( mask );
        if ( Avx512F.IsSupported )
        {
            if ( avail > 0 )
            {
                var packed = Avx512F.Compress( Vector512<int>.Zero, lanes, Vector512.Load( ids ) );
                int write = n < avail ? n : avail;
                Avx512F.MaskStore( pOut + t, Vector512.LessThan( Vector512<int>.Indices, Vector512.Create( write ) ), packed );
            }

            total = t + n;

            return;
        }

        // Without AVX-512: one store per match.
        while ( mask != 0 )
        {
            int lane = BitOperations.TrailingZeroCount( mask );
            mask &= mask - 1;
            if ( t < cap )
            {
                pOut[t] = ids[lane];
            }

            t++;
        }

        total = t;
    }

    // Appends all ids of a leaf (count is its entry count).
    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    private void AppendLeaf( int leaf, int count, int* pOut, int cap, ref int total )
    {
        AppendIds( Ids( leaf ), Vector512.LessThan( Vector512<int>.Indices, Vector512.Create( count ) ), pOut, cap, ref total );
    }

    // Appends the ids of a leaf's entries that intersect the query. (One expression, so that
    // the JIT keeps all five comparisons in mask registers.)
    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    private void AppendMatches( int leaf, int count, Vector512<int> x0, Vector512<int> y0, Vector512<int> x1, Vector512<int> y1,
        int* pOut, int cap, ref int total )
    {
        int* p = Rects( leaf );
        var lanes = Vector512.LessThan( Vector512<int>.Indices, Vector512.Create( count ) )
                  & Vector512.LessThanOrEqual( Vector512.Load( p ), x1 )
                  & Vector512.GreaterThanOrEqual( Vector512.Load( p + X1Offset ), x0 )
                  & Vector512.LessThanOrEqual( Vector512.Load( p + Y0Offset ), y1 )
                  & Vector512.GreaterThanOrEqual( Vector512.Load( p + Y1Offset ), y0 );
        AppendIds( p + IdsOffset, lanes, pOut, cap, ref total );
    }

    // Writes the ids of the entries intersecting the query to outIds (at most cap of them, and
    // never more than outIds.Length) and returns how many there are in total.
    public int Search( int x0, int y0, int x1, int y1, int[] outIds, int cap )
    {
        if ( _root < 0 )
        {
            return 0;
        }

        int length = outIds == null ? 0 : outIds.Length;
        if ( cap > length )
        {
            cap = length;
        }

        fixed ( int* pOut = outIds )
        {
            var vqx0 = Vector512.Create( x0 );
            var vqy0 = Vector512.Create( y0 );
            var vqx1 = Vector512.Create( x1 );
            var vqy1 = Vector512.Create( y1 );
            int total = 0;
            if ( _height == 1 )
            {
                AppendMatches( _root, _counts[_root], vqx0, vqy0, vqx1, vqy1, pOut, cap, ref total );
                GC.KeepAlive( this ); // see Insert

                return total;
            }

            if ( x0 == x1 && y0 == y1 )
            {
                int points = SearchPoint( vqx0, vqy0, pOut, cap );
                GC.KeepAlive( this );

                return points;
            }

            // Explicit DFS stack of (inside << 31) | (level << 27) | nodeIdx: node ids take 27
            // bits (MaxNodes), levels 4 (MaxHeight), and the sign bit marks a subtree that lies
            // inside the query, so all of its entries match and its boxes are not read (such an
            // entry is negative, which is what "packed < 0" tests).
            // Max entries <= 1 + 15 * (MaxHeight - 1) < 256.
            const int Inside = 1 << 31;
            byte* counts = _counts; // a local: fields are reloaded after every store through a pointer
            int* stack = stackalloc int[SearchStackCap];
            int sp = 0;
            stack[sp++] = ((_height - 1) << NodeIdBits) | _root;

            while ( sp > 0 )
            {
                int packed = stack[--sp];
                int node = packed & 0x07FFFFFF;
                int level = (packed >> NodeIdBits) & 0xF;
                int* d = Ids( node );

                if ( packed < 0 )
                {
                    // The subtree lies inside the query: report all of its entries.
                    int cnt = counts[node];
                    if ( level == 1 )
                    {
                        for ( int i = 0; i < cnt; i++ )
                        {
                            AppendLeaf( d[i], counts[d[i]], pOut, cap, ref total );
                        }
                    }
                    else
                    {
                        int childTag = Inside | ((level - 1) << NodeIdBits);
                        for ( int i = 0; i < cnt; i++ )
                        {
                            stack[sp++] = childTag | d[i];
                        }
                    }

                    continue;
                }

                int* p = Rects( node );
                uint mask = UsedSlots( IntersectMask( p, vqx0, vqy0, vqx1, vqy1 ), counts[node] );
                uint inside = mask & InsideMask( p, vqx0, vqy0, vqx1, vqy1 );

                if ( level == 1 )
                {
                    // Children are leaves: report them here instead of pushing them.
                    for ( uint m = inside; m != 0; m &= m - 1 )
                    {
                        int leaf = d[BitOperations.TrailingZeroCount( m )];
                        AppendLeaf( leaf, counts[leaf], pOut, cap, ref total );
                    }

                    for ( uint m = mask & ~inside; m != 0; m &= m - 1 )
                    {
                        int leaf = d[BitOperations.TrailingZeroCount( m )];
                        AppendMatches( leaf, counts[leaf], vqx0, vqy0, vqx1, vqy1, pOut, cap, ref total );
                    }
                }
                else
                {
                    int childLevel = (level - 1) << NodeIdBits;
                    while ( mask != 0 )
                    {
                        int lane = BitOperations.TrailingZeroCount( mask );
                        mask &= mask - 1;
                        stack[sp++] = ( int ) ((inside >> lane) << 31) | childLevel | d[lane];
                    }
                }
            }

            GC.KeepAlive( this );

            return total;
        }
    }

    // Streamlined point-stabbing path (2 query vectors, no containment checks).
    private int SearchPoint( Vector512<int> vpx, Vector512<int> vpy, int* pOut, int cap )
    {
        byte* counts = _counts; // a local: fields are reloaded after every store through a pointer
        int* stack = stackalloc int[SearchStackCap];
        int sp = 0;
        stack[sp++] = ((_height - 1) << NodeIdBits) | _root;
        int total = 0;

        while ( sp > 0 )
        {
            int packed = stack[--sp];
            int node = packed & 0x07FFFFFF;
            int level = packed >> NodeIdBits;

            int* d = Ids( node );
            uint mask = UsedSlots( IntersectMask( Rects( node ), vpx, vpy, vpx, vpy ), counts[node] );

            if ( level == 1 )
            {
                while ( mask != 0 )
                {
                    int leaf = d[BitOperations.TrailingZeroCount( mask )];
                    mask &= mask - 1;
                    AppendMatches( leaf, counts[leaf], vpx, vpy, vpx, vpy, pOut, cap, ref total );
                }
            }
            else
            {
                int childLevelShifted = (level - 1) << NodeIdBits;
                while ( mask != 0 )
                {
                    int lane = BitOperations.TrailingZeroCount( mask );
                    mask &= mask - 1;
                    stack[sp++] = childLevelShifted | d[lane];
                }
            }
        }

        return total;
    }

    // -------------------------------------------------------------- Nearest

    // Doubles a capacity until it reaches needed (checked: throws rather than wrapping).
    private static int GrownCapacity( int current, int initial, int needed )
    {
        long cap = current == 0 ? initial : 2L * current;
        while ( cap < needed )
        {
            cap *= 2;
        }

        return checked(( int ) cap);
    }

    private void EnsurePqCap( int needed )
    {
        if ( needed <= _pqCap )
        {
            return;
        }

        int newCap = GrownCapacity( _pqCap, InitialPqCap, needed );
        _pqKey = ( ulong* ) NativeMemory.AlignedRealloc( _pqKey, checked(( nuint ) (( ulong ) newCap * sizeof( ulong ))), BufferAlignment );
        _pqNode = ( int* ) NativeMemory.AlignedRealloc( _pqNode, checked(( nuint ) (( ulong ) newCap * sizeof( int ))), BufferAlignment );
        _pqCap = newCap;
    }

    private void EnsureResCap( int needed )
    {
        if ( needed <= _resCap )
        {
            return;
        }

        int newCap = GrownCapacity( _resCap, InitialResCap, needed );
        _resDist = ( long* ) NativeMemory.AlignedRealloc( _resDist, checked(( nuint ) (( ulong ) newCap * sizeof( long ))), BufferAlignment );
        _resId = ( int* ) NativeMemory.AlignedRealloc( _resId, checked(( nuint ) (( ulong ) newCap * sizeof( int ))), BufferAlignment );
        _resCap = newCap;
    }

    // The queue is a 4-ary min-heap: the children of slot i are 4i + 1 .. 4i + 4.
    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    private static void PqPush( ulong* keys, int* nodes, ref int count, ulong key, int node )
    {
        int i = count++;
        while ( i > 0 )
        {
            int parent = (i - 1) >> 2;
            if ( key >= keys[parent] )
            {
                break;
            }

            keys[i] = keys[parent];
            nodes[i] = nodes[parent];
            i = parent;
        }

        keys[i] = key;
        nodes[i] = node;
    }

    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    private static void PqPop( ulong* keys, int* nodes, ref int count, out ulong outKey, out int outNode )
    {
        outKey = keys[0];
        outNode = nodes[0];
        int n = --count;
        if ( n == 0 )
        {
            return;
        }

        ulong lastKey = keys[n];
        int lastNode = nodes[n];
        int i = 0;
        while ( true )
        {
            int c0 = (i << 2) + 1;
            if ( c0 >= n )
            {
                break;
            }

            int minC = c0;
            ulong minK = keys[c0];
            int end = c0 + 4;
            if ( end > n )
            {
                end = n;
            }

            for ( int c = c0 + 1; c < end; c++ )
            {
                ulong k = keys[c];
                if ( k < minK )
                {
                    minK = k;
                    minC = c;
                }
            }

            if ( lastKey <= minK )
            {
                break;
            }

            keys[i] = minK;
            nodes[i] = nodes[minC];
            i = minC;
        }

        keys[i] = lastKey;
        nodes[i] = lastNode;
    }

    // Squared distances from the query point to the 16 slots, stored to distances; bit i of
    // the result is set when slot i is in use and not farther than threshold (the other
    // slots are stored as long.MaxValue). Exact only when every coordinate of the used slots
    // is within FastRange of the query point (see Nearest).
    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    private static uint ComputeDistances( int* rects, int count, Vector512<int> px, Vector512<int> py,
        long threshold, long* distances )
    {
        var dx = Vector512.Max( Vector512<int>.Zero, Vector512.Max( Vector512.Load( rects ) - px, px - Vector512.Load( rects + X1Offset ) ) );
        var dy = Vector512.Max( Vector512<int>.Zero, Vector512.Max( Vector512.Load( rects + Y0Offset ) - py, py - Vector512.Load( rects + Y1Offset ) ) );
        var (dxLo, dxHi) = Vector512.Widen( dx );
        var (dyLo, dyHi) = Vector512.Widen( dy );
        var lo = dxLo * dxLo + dyLo * dyLo;
        var hi = dxHi * dxHi + dyHi * dyHi;

        var limit = Vector512.Create( threshold );
        var vcount = Vector512.Create( ( long ) count );
        var okLo = Vector512.LessThanOrEqual( lo, limit ) & Vector512.LessThan( Vector512<long>.Indices, vcount );
        var okHi = Vector512.LessThanOrEqual( hi, limit ) & Vector512.LessThan( Vector512<long>.Indices + Vector512.Create( 8L ), vcount );
        var none = Vector512.Create( long.MaxValue );
        Vector512.ConditionalSelect( okLo, lo, none ).Store( distances );
        Vector512.ConditionalSelect( okHi, hi, none ).Store( distances + 8 );

        return Bits( okLo, okHi );
    }

    // The best-first search computes squared distances in 32/64-bit lanes and keys its queue
    // by (distance << 4) | level. Both are exact while every coordinate in the tree is less
    // than FastRange from the query point (distances stay below 2^59); other queries use
    // NearestExact.
    private const long FastRange = 1L << 29;

    // Whether every coordinate in the tree is within FastRange of (x, y). Without inverted
    // rectangles the root's boxes contain all entries, so checking them is enough.
    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    private bool WithinFastRange( int x, int y )
    {
        if ( _hasInverted )
        {
            return false;
        }

        int* p = Rects( _root );
        var inRange = Vector512.GreaterThan( Vector512.Load( p ), Vector512.Create( ( int ) Math.Max( int.MinValue, x - FastRange ) ) )
                    & Vector512.LessThan( Vector512.Load( p + X1Offset ), Vector512.Create( ( int ) Math.Min( int.MaxValue, x + FastRange ) ) )
                    & Vector512.GreaterThan( Vector512.Load( p + Y0Offset ), Vector512.Create( ( int ) Math.Max( int.MinValue, y - FastRange ) ) )
                    & Vector512.LessThan( Vector512.Load( p + Y1Offset ), Vector512.Create( ( int ) Math.Min( int.MaxValue, y + FastRange ) ) );

        uint used = UsedSlots( 0xFFFF, _counts[_root] );

        return (( uint ) inRange.ExtractMostSignificantBits( ) & used) == used;
    }

    public int Nearest( int x, int y, int k, int[] outIds )
    {
        if ( k <= 0 || _root < 0 )
        {
            return 0;
        }

        int found;
        if ( !WithinFastRange( x, y ) )
        {
            found = NearestExact( x, y, k, outIds );
        }
        else if ( k == 1 )
        {
            var one = NearestSearch( x, y, new NearestOne { BestDist = long.MaxValue, BestId = int.MaxValue } );
            outIds[0] = one.BestId;
            found = 1;
        }
        else
        {
            found = NearestK( x, y, k, outIds );
        }

        GC.KeepAlive( this ); // see Insert

        return found;
    }

    // Exact nearest neighbours outside the fast range: squared distances need up to 66 bits,
    // so every entry's distance is computed in 128 bits and the entries are sorted by
    // (distance, id). A linear scan; only queries 2^29 or more away from some coordinate in
    // the tree, or trees that held an inverted rectangle since they were last empty, get here.
    private int NearestExact( int px, int py, int k, int[] outIds )
    {
        // Collect every entry with its exact squared distance.
        var all = new (UInt128 Dist, int Id)[_count];
        int n = 0;
        int* stack = stackalloc int[SearchStackCap]; // as in Search: at most 1 + 15 * (MaxHeight - 1)
        int sp = 0;
        stack[sp++] = ((_height - 1) << NodeIdBits) | _root;
        while ( sp > 0 )
        {
            int packed = stack[--sp];
            int node = packed & 0x07FFFFFF;
            int level = packed >> NodeIdBits;
            int cnt = _counts[node];
            int* d = Ids( node );
            if ( level > 0 )
            {
                for ( int i = 0; i < cnt; i++ )
                {
                    stack[sp++] = ((level - 1) << NodeIdBits) | d[i];
                }

                continue;
            }

            int* r = Rects( node );
            for ( int i = 0; i < cnt; i++ )
            {
                ulong dx = ( ulong ) Math.Max( 0L, Math.Max( ( long ) r[i] - px, ( long ) px - r[i + X1Offset] ) );
                ulong dy = ( ulong ) Math.Max( 0L, Math.Max( ( long ) r[i + Y0Offset] - py, ( long ) py - r[i + Y1Offset] ) );
                all[n++] = (( UInt128 ) dx * dx + ( UInt128 ) dy * dy, d[i]);
            }
        }

        // Sort by (distance, id) and report the first k.
        Array.Sort( all, 0, n );
        int found = Math.Min( k, n );
        for ( int i = 0; i < found; i++ )
        {
            outIds[i] = all[i].Id;
        }

        return found;
    }

    private int NearestK( int x, int y, int k, int[] outIds )
    {
        // The k best so far, in a max-heap ordered by (distance, id).
        int target = k < _count ? k : _count;
        long* stackDist = stackalloc long[StackResultCap];
        int* stackId = stackalloc int[StackResultCap];
        var many = new NearestMany { Dist = stackDist, Id = stackId, Target = target, WorstDist = long.MaxValue, WorstId = int.MaxValue };
        if ( target > StackResultCap )
        {
            EnsureResCap( target );
            many.Dist = _resDist;
            many.Id = _resId;
        }

        many = NearestSearch( x, y, many );

        // Extract from max-heap in reverse to produce ascending (dist, id) order.
        long* resDist = many.Dist;
        int* resId = many.Id;
        int resCount = many.Count;
        int n = resCount;
        for ( int outPos = n - 1; outPos >= 0; outPos-- )
        {
            outIds[outPos] = resId[0];
            int last = --resCount;
            if ( last > 0 )
            {
                ResHeapReplaceRoot( resDist, resId, last, resDist[last], resId[last] );
            }
        }

        return n;
    }

    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    private void PrefetchNode( int node )
    {
        int* p = Rects( node );
        Sse.Prefetch0( p );
        Sse.Prefetch0( p + X1Offset );
        Sse.Prefetch0( p + Y0Offset );
        Sse.Prefetch0( p + Y1Offset );
    }

    // What the shared best-first search needs from its results. Implemented by structs, so the
    // compiler makes one specialized copy of NearestSearch per kind, with the result state in
    // registers and the calls inlined.
    private interface INearestResults
    {
        // Entries and nodes farther than this cannot improve the results.
        long Cutoff { get; }

        // Offers an entry, which may already be farther than Cutoff.
        void Offer( long dist, int id );

        // Nothing can improve the results any more.
        bool Complete { get; }
    }

    // k = 1: the best entry so far.
    private struct NearestOne : INearestResults
    {
        public long BestDist;
        public int BestId;

        public long Cutoff
        {
            [MethodImpl( MethodImplOptions.AggressiveInlining )]
            get => BestDist;
        }

        [MethodImpl( MethodImplOptions.AggressiveInlining )]
        public void Offer( long dist, int id )
        {
            // BestDist may have dropped below this candidate's distance.
            if ( dist < BestDist || (dist == BestDist && id < BestId) )
            {
                BestDist = dist;
                BestId = id;
            }
        }

        // Distance 0 and the smallest possible id.
        public bool Complete
        {
            [MethodImpl( MethodImplOptions.AggressiveInlining )]
            get => BestDist == 0 && BestId == int.MinValue;
        }
    }

    // k > 1: the best Target entries so far, in a max-heap ordered by (distance, id).
    private struct NearestMany : INearestResults
    {
        public long* Dist;
        public int* Id;
        public int Count;
        public int Target;
        public long WorstDist;
        public int WorstId;

        public long Cutoff
        {
            [MethodImpl( MethodImplOptions.AggressiveInlining )]
            get => WorstDist;
        }

        [MethodImpl( MethodImplOptions.AggressiveInlining )]
        public void Offer( long dist, int id )
        {
            if ( Count < Target )
            {
                int count = Count;
                ResHeapPush( Dist, Id, ref count, dist, id );
                Count = count;

                if ( count == Target )
                {
                    WorstDist = Dist[0];
                    WorstId = Id[0];
                }
            }
            else if ( dist < WorstDist || (dist == WorstDist && id < WorstId) )
            {
                // (WorstDist may have dropped below this candidate's distance.)
                ResHeapReplaceRoot( Dist, Id, Target, dist, id );
                WorstDist = Dist[0];
                WorstId = Id[0];
            }
        }

        public bool Complete
        {
            [MethodImpl( MethodImplOptions.AggressiveInlining )]
            get => false;
        }
    }

    // Best-first search: nodes wait in a min-heap keyed by (distance << 4) | level, the nearest
    // child of an internal node is visited directly when no queued node is nearer. On the way
    // down to the first leaf, the other children are only set aside: that leaf gives a cutoff
    // which most of them exceed, so they never enter the heap.
    private T NearestSearch<T>( int px, int py, T results ) where T : struct, INearestResults
    {
        // Room for all deferred children.
        EnsurePqCap( M * (_height + 1) );

        ulong* deferKey = stackalloc ulong[M * MaxHeight];
        int* deferNode = stackalloc int[M * MaxHeight];
        int deferCount = 0;
        bool deferring = true;
        int pqCount = 0;

        int cur = _root;
        int level = _height - 1;
        long curDist = 0;
        long* distances = stackalloc long[M];
        var queryX = Vector512.Create( px );
        var queryY = Vector512.Create( py );

        while ( true )
        {
            // The queue's buffers until it grows; pqLimit keeps room for one node's children.
            ulong* pqKey = _pqKey;
            int* pqNode = _pqNode;
            int pqLimit = _pqCap - M;
            while ( true )
            {
                if ( curDist > results.Cutoff )
                {
                    goto Done;
                }

                int* r = Rects( cur );
                int* d = Ids( cur );
                uint candidates = ComputeDistances( r, _counts[cur], queryX, queryY, results.Cutoff, distances );

                if ( level == 0 )
                {
                    while ( candidates != 0 )
                    {
                        int lane = BitOperations.TrailingZeroCount( candidates );
                        candidates &= candidates - 1;
                        results.Offer( distances[lane], d[lane] );
                    }

                    if ( results.Complete )
                    {
                        goto Done;
                    }

                    if ( deferring )
                    {
                        // The first leaf gives a cutoff: queue only the set-aside children within it.
                        deferring = false;
                        long cutoff = results.Cutoff;
                        for ( int i = 0; i < deferCount; i++ )
                        {
                            if ( ( long ) (deferKey[i] >> LevelBits) <= cutoff )
                            {
                                PqPush( pqKey, pqNode, ref pqCount, deferKey[i], deferNode[i] );
                            }
                        }
                    }
                }
                else if ( candidates != 0 )
                {
                    if ( !deferring && pqCount > pqLimit )
                    {
                        break;
                    }

                    ulong childLevel = ( ulong ) (level - 1);

                    // The nearest child (the first on ties) is visited next; the others are queued.
                    // A scalar scan: its branches are predicted well enough, and unlike a vector
                    // reduction it lets the next node's loads start early.
                    int nearest = BitOperations.TrailingZeroCount( candidates );
                    long nearestDist = distances[nearest];
                    for ( uint m = candidates & (candidates - 1); m != 0; m &= m - 1 )
                    {
                        int lane = BitOperations.TrailingZeroCount( m );
                        long dist = distances[lane];
                        int other = lane;
                        if ( dist < nearestDist )
                        {
                            other = nearest;
                            nearest = lane;
                            (dist, nearestDist) = (nearestDist, dist);
                        }

                        ulong key = (( ulong ) dist << LevelBits) | childLevel;
                        if ( deferring )
                        {
                            deferKey[deferCount] = key;
                            deferNode[deferCount++] = d[other];
                        }
                        else
                        {
                            PqPush( pqKey, pqNode, ref pqCount, key, d[other] );
                        }
                    }

                    ulong nearestKey = (( ulong ) nearestDist << LevelBits) | childLevel;
                    if ( deferring || pqCount == 0 || nearestKey <= pqKey[0] )
                    {
                        cur = d[nearest];
                        curDist = nearestDist;
                        level = ( int ) childLevel;
                        continue;
                    }

                    PqPush( pqKey, pqNode, ref pqCount, nearestKey, d[nearest] );
                }

                if ( pqCount == 0 )
                {
                    goto Done;
                }

                PqPop( pqKey, pqNode, ref pqCount, out ulong nextKey, out cur );
                curDist = ( long ) (nextKey >> LevelBits);
                level = ( int ) (nextKey & 0xF);

                // The new head of the queue is likely visited soon: start loading its boxes.
                if ( Sse.IsSupported && pqCount > 0 )
                {
                    PrefetchNode( pqNode[0] );
                }
            }

            // The queue may need room for a node's children: grow it outside the search loop.
            EnsurePqCap( pqCount + 2 * M );
        }

    Done:
        return results;
    }

    // The results are a binary max-heap ordered by (distance, id): the root is the worst one.
    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    private static void ResHeapPush( long* dists, int* ids, ref int count, long dist, int id )
    {
        int i = count++;
        while ( i > 0 )
        {
            int parent = (i - 1) >> 1;
            long pd = dists[parent];
            if ( dist < pd || (dist == pd && id <= ids[parent]) )
            {
                break;
            }

            dists[i] = pd;
            ids[i] = ids[parent];
            i = parent;
        }

        dists[i] = dist;
        ids[i] = id;
    }

    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    private static void ResHeapReplaceRoot( long* dists, int* ids, int count, long dist, int id )
    {
        int i = 0;
        while ( true )
        {
            int left = (i << 1) + 1;
            if ( left >= count )
            {
                break;
            }

            int best = left;
            long bd = dists[left];
            int bi = ids[left];
            int right = left + 1;
            if ( right < count )
            {
                long rd = dists[right];
                int ri = ids[right];
                if ( rd > bd || (rd == bd && ri > bi) )
                {
                    best = right;
                    bd = rd;
                    bi = ri;
                }
            }

            if ( dist > bd || (dist == bd && id >= bi) )
            {
                break;
            }

            dists[i] = bd;
            ids[i] = bi;
            i = best;
        }

        dists[i] = dist;
        ids[i] = id;
    }
}
