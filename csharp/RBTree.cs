using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;

// Red-black tree from long keys to long values.
//
// Storage: nodes are 16-byte {Key, Left, Right} records in one native array, and values sit in a
// parallel native array, so a search touches only keys and links (half the cache footprint of
// 32-byte nodes with 8-byte pointers). Children are 32-bit links counted in 8-byte units, so a
// node's fields are one scaled-index load away.
//
// Nodes are packed 31 to a 512-byte block (one slot left empty). With a dense array, nodes allocated
// 2^k apart sit a multiple of 4 KiB apart and compete for the same L1 cache set; ascending inserts
// build exactly such a right spine, which then misses L1 on every descent. The gap breaks the stride.
//
// Colors are kept on the edges: bit 31 of a link is the color of the child it points to (1 = red).
// Rebalancing can therefore read the color of an uncle or of nephews from a node it already holds,
// instead of loading those nodes (usually cache misses in a large tree).
//
// Node 0 is a header whose Left link is the root (always black), so every node, the root included,
// has a parent link and rotations need no root special case. Link 0 also means "no child".
//
// Lifetime: the finalizer frees the native memory. The methods copy the native pointers into locals
// and can stop using `this` before they are done with them, so a caller holding no other reference
// could see the object collected, and the memory freed, in the middle of a call. Every public method
// that touches native memory therefore runs GC.KeepAlive(this) after its last native access: TryGet
// before each of its returns, the others after calling their *Core method.
[SkipLocalsInit]
public sealed unsafe class RBTree
{
    // Node fields, at the byte address nodes + link * 8: Key (+0), Left link (+8), Right link (+12).
    [StructLayout( LayoutKind.Sequential )]
    private struct Node
    {
        public long Key;
        public uint Left;
        public uint Right;
    }

    // Links: bit 31 is the color of the child, the other bits address it.
    private const uint Red = 0x8000_0000u;
    private const uint LinkMask = 0x7FFF_FFFFu;
    private const ulong BothLinksMask = 0x7FFF_FFFF_7FFF_FFFFul;

    // Path entries (Insert and Remove): a node's link with the direction taken from it in bit 31.
    private const int DirShift = 31;
    private const uint WentRight = 1u << DirShift;
    private const uint EntryMask = ~WentRight;

    private const uint NodeWords = 2;          // 8-byte words per node
    private const uint BlockWords = 64;        // words per block of 31 nodes
    private const uint InitialWords = BlockWords * 2;

    // Deepest possible path: at most 2 * log2(2^31) = 62 levels, plus the header.
    private const int MaxPath = 64;

    // Every link must fit in 31 bits. On 32-bit platforms the node array (8 bytes per word) must
    // also stay addressable, so the cap is lower there. IntPtr.Size is a JIT-time constant.
    private static uint MaxWords => IntPtr.Size == 8 ? 1u << 31 : 1u << 28;

    private byte* _nodes;
    private byte* _values; // parallel to _nodes, see ValueAt
    private uint _bump;    // link of the first never-used node
    private uint _limit;   // words allocated (a multiple of BlockWords)
    private uint _free;    // head of the free list (linked through Left), 0 = empty
    private int _count;
    private uint* _path;   // descent path scratch for Insert and Remove (writers need exclusive access anyway)

    public RBTree( )
    {
        _nodes = ( byte* ) NativeMemory.Alloc( InitialWords * 8 );
        _values = ( byte* ) NativeMemory.Alloc( InitialWords * 4 );
        _path = ( uint* ) NativeMemory.Alloc( MaxPath * sizeof( uint ) );

        *( Node* ) _nodes = default; // header of an empty tree
        _limit = InitialWords;
        _bump = NodeWords;
    }

    ~RBTree( )
    {
        NativeMemory.Free( _nodes );
        NativeMemory.Free( _values );
        NativeMemory.Free( _path );

        _nodes = null;
        _values = null;
        _path = null;
    }

    public int Count
    {
        [MethodImpl( MethodImplOptions.AggressiveInlining )]
        get => _count;
    }

    // Field accessors for the node with (color-free) link x. They are written as fresh address
    // expressions so that the JIT folds each into a scaled-index load instead of computing the
    // node address first (one more step on the dependent chain of a descent).
    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    private static Node* At( byte* nodes, uint x ) => ( Node* ) (nodes + ( nuint ) x * 8);

    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    private static long KeyOf( byte* nodes, uint x ) => *( long* ) (nodes + ( nuint ) x * 8);

    // Both links in one load; take them apart with Child.
    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    private static ulong LinksOf( byte* nodes, uint x ) => *( ulong* ) (nodes + ( nuint ) x * 8 + 8);

    // Child d (0 = left, 1 = right) of a link pair loaded by LinksOf, selected without a branch.
    // Left is the uint at the lower address, which is the low half of the pair only on
    // little-endian machines. IsLittleEndian is a JIT-time constant, so this stays one shift.
    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    private static uint Child( ulong links, uint d )
    {
        if ( !BitConverter.IsLittleEndian )
        {
            d ^= 1;
        }

        return ( uint ) (links >> ( int ) (d << 5));
    }

    // The two links as an array: [0] = left, [1] = right.
    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    private static uint* LinksPtr( byte* nodes, uint x ) => ( uint* ) (nodes + ( nuint ) x * 8 + 8);

    // The value of the node with link x (values are 8 bytes, nodes 16).
    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    private static long* ValueAt( byte* values, uint x ) => ( long* ) (values + ( nuint ) x * 4);

    // The child slot that path entry e went through.
    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    private static uint* Slot( byte* nodes, uint e ) => LinksPtr( nodes, e & EntryMask ) + (e >> DirShift);

    // The root link, kept in the header's Left slot.
    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    private static uint RootOf( byte* nodes )
    {
        uint root = (( Node* ) nodes)->Left;
        Debug.Assert( (root & Red) == 0, "the root is always black" );

        return root;
    }

    [MethodImpl( MethodImplOptions.NoInlining )]
    private void Grow( )
    {
        uint words = _limit;
        if ( words >= MaxWords )
        {
            throw new InvalidOperationException( "RBTree is full" );
        }

        words *= 2;

        // Plain realloc: large blocks are remapped rather than copied. Each field is assigned as
        // soon as its block is reallocated, so if the second Realloc throws OutOfMemoryException
        // both still point to live blocks and _limit still describes the smaller size.
        _nodes = ( byte* ) NativeMemory.Realloc( _nodes, checked(( nuint ) words * 8) );
        _values = ( byte* ) NativeMemory.Realloc( _values, checked(( nuint ) words * 4) );
        _limit = words;
    }

    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    public bool TryGet( long key, out long value )
    {
        // GC.KeepAlive sits before each return rather than in a wrapper: constant returns let the
        // inlined lookup branch straight into the caller's test of the result.
        byte* nodes = _nodes;
        uint x = RootOf( nodes );
        while ( x != 0 )
        {
            ulong links = LinksOf( nodes, x ) & BothLinksMask;
            long k = KeyOf( nodes, x );
            if ( key == k )
            {
                value = *ValueAt( _values, x );
                GC.KeepAlive( this ); // see "Lifetime" above

                return true;
            }

            x = Child( links, Unsafe.BitCast<bool, byte>( key > k ) );
        }

        value = 0;
        GC.KeepAlive( this ); // see "Lifetime" above

        return false;
    }

    public bool Insert( long key, long value )
    {
        bool added = InsertCore( key, value );
        GC.KeepAlive( this ); // see "Lifetime" above

        return added;
    }

    private bool InsertCore( long key, long value )
    {
        if ( _free == 0 && _bump >= _limit )
        {
            // No free node. Handled out of line, so that the descent below contains no call (a call
            // would make the JIT keep the loop's variables on the stack).
            return InsertIntoFullPool( key, value );
        }

        byte* nodes = _nodes;
        byte* values = _values;

        // path[i] = entry of the i-th node on the way down; path[0] = header. It lives in the object
        // rather than in a stackalloc, which saves the stack probe and the stack-cookie check on
        // every call.
        uint* path = _path;
        path[0] = 0;
        nint sp = 1;
        uint x = RootOf( nodes );
        while ( x != 0 )
        {
            long k = KeyOf( nodes, x );
            if ( key == k )
            {
                *ValueAt( values, x ) = value;

                return false;
            }

            Debug.Assert( sp < MaxPath );
            if ( key > k )
            {
                path[sp++] = x | WentRight;
                x = LinksPtr( nodes, x )[1] & LinkMask;
            }
            else
            {
                path[sp++] = x;
                x = LinksPtr( nodes, x )[0] & LinkMask;
            }
        }

        // Take a free node, or else the next never-used one.
        uint z = _free;
        if ( z != 0 )
        {
            _free = At( nodes, z )->Left;
        }
        else
        {
            z = _bump;
            uint next = z + NodeWords;
            if ( (next & (BlockWords - 1)) == BlockWords - 2 )
            {
                next += 2; // skip the block's empty slot
            }

            _bump = next;
        }

        At( nodes, z )->Key = key;
        *( ulong* ) LinksPtr( nodes, z ) = 0; // no children
        *ValueAt( values, z ) = value;
        _count++;

        if ( sp == 1 )
        {
            (( Node* ) nodes)->Left = z; // the first node: a black root

            return true;
        }

        // Attach z as a red leaf.
        *Slot( nodes, path[sp - 1] ) = z | Red;

        // Bottom-up fixup. path[sp - 1] is the parent of a red node; path[0] (the header) is never
        // the parent of a red node, because the root is black.
        while ( sp >= 3 )
        {
            uint pe = path[sp - 1];
            uint ge = path[sp - 2];
            uint gd = ge >> DirShift;
            uint* g = LinksPtr( nodes, ge & EntryMask );
            uint pLink = g[gd];
            if ( (pLink & Red) == 0 )
            {
                return true; // the parent is black
            }

            uint uLink = g[gd ^ 1];
            if ( (uLink & Red) != 0 )
            {
                // Red uncle: parent and uncle turn black, the grandparent red; go on two levels up.
                g[gd] = pLink & LinkMask;
                g[gd ^ 1] = uLink & LinkMask;

                sp -= 2;
                if ( sp == 1 )
                {
                    return true; // the grandparent is the root and stays black
                }

                *Slot( nodes, path[sp - 1] ) |= Red;
                continue;
            }

            // Black uncle: one or two rotations, then done.
            uint p = pe & EntryMask;
            uint pd = pe >> DirShift;
            uint* pl = LinksPtr( nodes, p );
            uint top;
            if ( pd == gd )
            {
                // Outer child: single rotation at the grandparent.
                g[gd] = pl[gd ^ 1];
                pl[gd ^ 1] = (ge & EntryMask) | Red;
                top = p;
            }
            else
            {
                // Inner child c: double rotation, c ends up on top.
                uint c = pl[pd] & LinkMask;
                uint* cl = LinksPtr( nodes, c );
                pl[pd] = cl[gd];
                g[gd] = cl[pd];
                cl[gd] = p | Red;
                cl[pd] = (ge & EntryMask) | Red;
                top = c;
            }

            *Slot( nodes, path[sp - 3] ) = top; // the new top of the subtree is black

            return true;
        }

        return true;
    }

    // Insert when no node is free. Updating an existing key needs no new node, so it is tried
    // first: it must succeed even when growing would fail. Runs inside Insert, which keeps the
    // object alive.
    [MethodImpl( MethodImplOptions.NoInlining )]
    private bool InsertIntoFullPool( long key, long value )
    {
        byte* nodes = _nodes;
        uint x = RootOf( nodes );
        while ( x != 0 )
        {
            long k = KeyOf( nodes, x );
            if ( key == k )
            {
                *ValueAt( _values, x ) = value;

                return false;
            }

            x = LinksPtr( nodes, x )[key > k ? 1 : 0] & LinkMask;
        }

        Grow( );

        return Insert( key, value ); // now there is room
    }

    public bool Remove( long key )
    {
        bool removed = RemoveCore( key );
        GC.KeepAlive( this ); // see "Lifetime" above

        return removed;
    }

    private bool RemoveCore( long key )
    {
        // Find the node x with the key, recording the path down to it.
        byte* nodes = _nodes;
        uint* path = _path;
        path[0] = 0;
        nint sp = 1;
        uint x = RootOf( nodes );
        while ( true )
        {
            if ( x == 0 )
            {
                return false;
            }

            ulong links = LinksOf( nodes, x ) & BothLinksMask;
            long k = KeyOf( nodes, x );
            if ( key == k )
            {
                break;
            }

            uint d = Unsafe.BitCast<bool, byte>( key > k );
            Debug.Assert( sp < MaxPath );
            path[sp++] = x | (d << DirShift);
            x = Child( links, d );
        }

        // Unlink x.
        uint* xSlot = Slot( nodes, path[sp - 1] ); // the link that points to x
        uint* xl = LinksPtr( nodes, x );
        uint xLeft = xl[0];
        uint xRight = xl[1];
        bool fixup = false;
        if ( (xLeft & LinkMask) == 0 || (xRight & LinkMask) == 0 )
        {
            // At most one child, which then is red (or x is a leaf).
            uint child = (xLeft & LinkMask) != 0 ? xLeft : xRight;
            if ( (*xSlot & Red) != 0 )
            {
                *xSlot = child;             // x was red, hence a leaf: child is 0
            }
            else if ( (child & Red) != 0 )
            {
                *xSlot = child & LinkMask;  // the red child takes x's place and turns black
            }
            else
            {
                *xSlot = child;             // a black leaf goes away: one black is missing
                fixup = true;
            }
        }
        else
        {
            // Two children: the successor s (leftmost node of the right subtree) takes x's place
            // and color. Nodes are relinked rather than having keys and values copied.
            //
            // s has no left child, so the black height below its left side is 0; its right link is
            // therefore either null or a red leaf. Taking s out of its old place removes one black
            // from that path exactly when s was black. A red right child then turns black and makes
            // up for it; if the right link is null, the fixup starts at s's old parent, path[sp - 1].
            Debug.Assert( sp < MaxPath );
            nint xPos = sp++;
            uint s = xRight & LinkMask;
            uint sl = LinksPtr( nodes, s )[0] & LinkMask;
            while ( sl != 0 )
            {
                Debug.Assert( sp < MaxPath );
                path[sp++] = s; // went left
                s = sl;
                sl = LinksPtr( nodes, s )[0] & LinkMask;
            }

            uint* sLinks = LinksPtr( nodes, s );
            uint sRight = sLinks[1];
            *xSlot = s | (*xSlot & Red);
            path[xPos] = s | WentRight; // s now stands where x was; the path continues to its right
            sLinks[0] = xLeft;

            if ( sp == xPos + 1 )
            {
                // s was x's right child and keeps its right link; its old parent is s itself in x's
                // place, and the missing black (if any) is in its right subtree.
                if ( (xRight & Red) == 0 )
                {
                    if ( (sRight & Red) != 0 )
                    {
                        sLinks[1] = sRight & LinkMask;
                    }
                    else
                    {
                        fixup = true;
                    }
                }
            }
            else
            {
                // s was the left child of path[sp - 1]; its right link takes its old place, and the
                // missing black (if any) is in the left subtree of path[sp - 1].
                uint* sParent = LinksPtr( nodes, path[sp - 1] & EntryMask );
                uint sOld = sParent[0];
                sLinks[1] = xRight;

                if ( (sOld & Red) != 0 )
                {
                    sParent[0] = sRight;
                }
                else if ( (sRight & Red) != 0 )
                {
                    sParent[0] = sRight & LinkMask;
                }
                else
                {
                    sParent[0] = sRight;
                    fixup = true;
                }
            }
        }

        if ( --_count == 0 )
        {
            // Empty tree: start the node pool over, so refills get fresh, contiguous nodes.
            _bump = NodeWords;
            _free = 0;

            return true;
        }

        // Put x on the free list.
        xl[0] = _free;
        _free = x;

        if ( !fixup )
        {
            return true;
        }

        // Bottom-up fixup: the subtree in direction d below p is one black short.
        while ( sp > 1 )
        {
            uint pe = path[sp - 1];
            uint p = pe & EntryMask;
            uint d = pe >> DirShift;
            uint* pSlot = Slot( nodes, path[sp - 2] );
            uint* pl = LinksPtr( nodes, p );
            uint wLink = pl[d ^ 1];
            if ( (wLink & Red) != 0 )
            {
                // Red sibling w: rotate it above p; p turns red and gets a black sibling (w's inner
                // child). The path now misses w between path[sp - 2] and p; only pSlot is updated.
                // That is enough because p is red from here on, so every branch below returns: with
                // two black nephews the red p absorbs the missing black, otherwise a rotation ends it.
                uint* wl0 = LinksPtr( nodes, wLink & LinkMask );
                uint inner = wl0[d];
                pl[d ^ 1] = inner;
                wl0[d] = p | Red;
                *pSlot = wLink & LinkMask;
                pSlot = wl0 + d;
                wLink = inner;
            }

            // The sibling w is black (and exists).
            uint* wl = LinksPtr( nodes, wLink );
            uint near = wl[d];
            uint far = wl[d ^ 1];
            if ( ((near | far) & Red) == 0 )
            {
                // Both nephews black: w turns red; a red p absorbs the missing black.
                pl[d ^ 1] = wLink | Red;

                if ( (*pSlot & Red) != 0 )
                {
                    *pSlot &= LinkMask;

                    return true;
                }

                sp--;
                continue;
            }

            uint pColor = *pSlot & Red;
            if ( (far & Red) == 0 )
            {
                // Near nephew red, far nephew black: double rotation, the near nephew goes on top.
                uint c = near & LinkMask;
                uint* cl = LinksPtr( nodes, c );
                pl[d ^ 1] = cl[d];
                wl[d] = cl[d ^ 1];
                cl[d] = p;
                cl[d ^ 1] = wLink;
                *pSlot = c | pColor;
            }
            else
            {
                // Far nephew red: single rotation, w goes on top.
                pl[d ^ 1] = near;
                wl[d] = p;
                wl[d ^ 1] = far & LinkMask;
                *pSlot = wLink | pColor;
            }

            return true;
        }

        return true;
    }

    public int Range( long lo, long hi, long[] outKeys, long[] outVals, int limit )
    {
        int count = RangeCore( lo, hi, outKeys, outVals, limit );
        GC.KeepAlive( this ); // see "Lifetime" above

        return count;
    }

    private int RangeCore( long lo, long hi, long[] outKeys, long[] outVals, int limit )
    {
        byte* nodes = _nodes;
        uint x = RootOf( nodes );
        if ( x == 0 || limit <= 0 || lo > hi )
        {
            return 0;
        }

        if ( ( uint ) limit > ( uint ) outKeys.Length || ( uint ) limit > ( uint ) outVals.Length )
        {
            throw new ArgumentOutOfRangeException( nameof( limit ) );
        }

        // Descend towards lo, stacking the nodes in [lo, hi] whose left part is still to be visited.
        uint* stack = stackalloc uint[MaxPath];
        nint sp = 0;
        ulong span = unchecked(( ulong ) (hi - lo));
        while ( x != 0 )
        {
            ulong links = LinksOf( nodes, x ) & BothLinksMask;
            long k = KeyOf( nodes, x );
            if ( unchecked(( ulong ) (k - lo)) <= span )
            {
                Debug.Assert( sp < MaxPath );
                stack[sp++] = x;
                if ( k == lo )
                {
                    break;
                }
            }

            x = Child( links, Unsafe.BitCast<bool, byte>( k < lo ) );
        }

        if ( sp == 0 )
        {
            return 0;
        }

        // Walk the nodes in key order from the top of the stack, copying keys and values out.
        byte* values = _values;
        ref long keysRef = ref MemoryMarshal.GetArrayDataReference( outKeys );
        ref long valsRef = ref MemoryMarshal.GetArrayDataReference( outVals );
        int count = 0;
        x = stack[--sp];
        while ( true )
        {
            long k = KeyOf( nodes, x );
            if ( k > hi )
            {
                break;
            }

            Unsafe.Add( ref keysRef, count ) = k;
            Unsafe.Add( ref valsRef, count ) = *ValueAt( values, x );

            if ( ++count == limit )
            {
                break;
            }

            uint r = LinksPtr( nodes, x )[1] & LinkMask;
            if ( r != 0 )
            {
                // Next is the leftmost node of the right subtree.
                x = r;
                while ( true )
                {
                    ulong links = LinksOf( nodes, x );
                    uint l = Child( links, 0 ) & LinkMask;
                    if ( l == 0 )
                    {
                        break;
                    }

                    if ( Sse.IsSupported )
                    {
                        // x comes after its left subtree: start fetching its value and right child
                        // now, so those misses overlap with the walk down the left side.
                        Sse.Prefetch0( values + ( nuint ) x * 4 );
                        Sse.Prefetch0( nodes + ( nuint ) (Child( links, 1 ) & LinkMask) * 8 );
                    }

                    Debug.Assert( sp < MaxPath );
                    stack[sp++] = x;
                    x = l;
                }
            }
            else
            {
                if ( sp == 0 )
                {
                    break;
                }

                x = stack[--sp];
            }
        }

        return count;
    }

    public int Height( )
    {
        byte* nodes = _nodes;
        int height = HeightOf( nodes, RootOf( nodes ) );
        GC.KeepAlive( this ); // see "Lifetime" above

        return height;
    }

    private static int HeightOf( byte* nodes, uint x )
    {
        if ( x == 0 )
        {
            return 0;
        }

        uint* links = LinksPtr( nodes, x );
        int lh = HeightOf( nodes, links[0] & LinkMask );
        int rh = HeightOf( nodes, links[1] & LinkMask );

        return (lh > rh ? lh : rh) + 1;
    }
}
