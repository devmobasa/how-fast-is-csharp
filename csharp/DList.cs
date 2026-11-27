using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

public sealed unsafe class DList
{
    private const uint InitialCapacity = 64;
    private const uint FastGrowthThreshold = 4 * 1024 * 1024; // 64 MB of 16-byte nodes

    [StructLayout( LayoutKind.Sequential )]
    private struct Node
    {
        public uint Next;
        public uint Prev;
        public long Value;
    }

    // Handles are offsets in eight-byte units, so both links fit in one word.
    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    private static Node* NodeAt( Node* nodes, ulong handle )
        => ( Node* ) (( byte* ) nodes + (( nuint ) handle << 3));

    private Node* _nodes;
    private uint _capacity;
    private uint _allocated;
    private uint _freeHead;
    private int _count;

    public DList( )
    {
        // Node 0 is the sentinel: its Next is the first node and its Prev is the last one.
        Node* nodes = ( Node* ) NativeMemory.Alloc( ( nuint ) InitialCapacity * ( nuint ) sizeof( Node ) );
        nodes[0].Next = 0;
        nodes[0].Prev = 0;
        nodes[0].Value = 0;

        _nodes = nodes;
        _capacity = InitialCapacity;
        _allocated = 1;
        _freeHead = 0;
        _count = 0;
    }

    ~DList( )
    {
        Node* nodes = _nodes;
        if ( nodes != null )
        {
            _nodes = null;
            NativeMemory.Free( nodes );
        }
    }

    public int Count
    {
        [MethodImpl( MethodImplOptions.AggressiveInlining )]
        get => _count;
    }

    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    private uint AllocNode( )
    {
        // The free list holds handles, linked through Next.
        uint idx = _freeHead;
        if ( idx != 0 )
        {
            _freeHead = NodeAt( _nodes, idx )->Next;

            return idx;
        }

        // _allocated counts 16-byte nodes, so a new node's handle is its index times two.
        idx = _allocated;
        if ( idx < _capacity )
        {
            _allocated = idx + 1;

            return idx << 1;
        }

        return GrowAndAlloc( );
    }

    [MethodImpl( MethodImplOptions.NoInlining )]
    private uint GrowAndAlloc( )
    {
        // If the shift overflows, fall back to the largest capacity, or fail when already there.
        uint oldCap = _capacity;
        uint newCap = oldCap < FastGrowthThreshold ? (oldCap << 2) : (oldCap << 1);
        if ( newCap <= oldCap )
        {
            newCap = int.MaxValue;
            if ( newCap <= oldCap )
            {
                throw new OutOfMemoryException( );
            }
        }

        _nodes = ( Node* ) NativeMemory.Realloc( _nodes, ( nuint ) newCap * ( nuint ) sizeof( Node ) );
        _capacity = newCap;

        uint idx = _allocated;
        _allocated = idx + 1;

        return idx << 1;
    }

    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    public ulong PushFront( long value )
    {
        // AllocNode can move the array, so _nodes is read after it.
        uint idx = AllocNode( );
        Node* nodes = _nodes;

        uint first = nodes[0].Next;
        NodeAt( nodes, first )->Prev = idx;
        nodes[0].Next = idx;

        Node* p = NodeAt( nodes, idx );
        p->Next = first;
        p->Prev = 0;
        p->Value = value;
        _count++;

        return idx;
    }

    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    public ulong PushBack( long value )
    {
        uint idx = AllocNode( );
        Node* nodes = _nodes;

        uint last = nodes[0].Prev;
        NodeAt( nodes, last )->Next = idx;
        nodes[0].Prev = idx;

        Node* p = NodeAt( nodes, idx );
        p->Next = 0;
        p->Prev = last;
        p->Value = value;
        _count++;

        return idx;
    }

    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    public ulong InsertBefore( ulong node, long value )
    {
        uint idx = AllocNode( );
        Node* nodes = _nodes;

        Node* target = NodeAt( nodes, node );
        uint prev = target->Prev;
        NodeAt( nodes, prev )->Next = idx;
        target->Prev = idx;

        Node* p = NodeAt( nodes, idx );
        p->Next = ( uint ) node;
        p->Prev = prev;
        p->Value = value;
        _count++;

        return idx;
    }

    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    public ulong InsertAfter( ulong node, long value )
    {
        uint idx = AllocNode( );
        Node* nodes = _nodes;

        Node* target = NodeAt( nodes, node );
        uint next = target->Next;
        NodeAt( nodes, next )->Prev = idx;
        target->Next = idx;

        Node* p = NodeAt( nodes, idx );
        p->Next = next;
        p->Prev = ( uint ) node;
        p->Value = value;
        _count++;

        return idx;
    }

    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    public long Remove( ulong node )
    {
        Node* nodes = _nodes;
        Node* p = NodeAt( nodes, node );
        uint next = p->Next;
        uint prev = p->Prev;
        long value = p->Value;

        NodeAt( nodes, prev )->Next = next;
        NodeAt( nodes, next )->Prev = prev;

        p->Next = _freeHead;
        _freeHead = ( uint ) node;
        _count--;

        return value;
    }

    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    public bool TryPopFront( out long value )
    {
        Node* nodes = _nodes;
        uint first = nodes[0].Next;
        if ( first == 0 )
        {
            value = 0;

            return false;
        }

        Node* p = NodeAt( nodes, first );
        uint next = p->Next;
        value = p->Value;
        nodes[0].Next = next;
        NodeAt( nodes, next )->Prev = 0;

        p->Next = _freeHead;
        _freeHead = first;
        _count--;

        return true;
    }

    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    public bool TryPopBack( out long value )
    {
        Node* nodes = _nodes;
        uint last = nodes[0].Prev;
        if ( last == 0 )
        {
            value = 0;

            return false;
        }

        Node* p = NodeAt( nodes, last );
        uint prev = p->Prev;
        value = p->Value;
        nodes[0].Prev = prev;
        NodeAt( nodes, prev )->Next = 0;

        p->Next = _freeHead;
        _freeHead = last;
        _count--;

        return true;
    }

    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    public void MoveToFront( ulong node )
    {
        Node* nodes = _nodes;
        uint first = nodes[0].Next;
        if ( node == first )
        {
            return;
        }

        Node* p = NodeAt( nodes, node );
        uint prev = p->Prev;
        uint next = p->Next;
        NodeAt( nodes, prev )->Next = next;
        NodeAt( nodes, next )->Prev = prev;

        uint n = ( uint ) node;
        p->Prev = 0;
        p->Next = first;
        NodeAt( nodes, first )->Prev = n;
        nodes[0].Next = n;
    }

    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    public ulong Front( ) => _nodes[0].Next;

    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    public ulong Back( ) => _nodes[0].Prev;

    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    public ulong Next( ulong node ) => NodeAt( _nodes, node )->Next;

    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    public ulong Prev( ulong node ) => NodeAt( _nodes, node )->Prev;

    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    public long Get( ulong node ) => NodeAt( _nodes, node )->Value;
}
