using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

public sealed unsafe class UnionFind
{
    // Arrays of at least one 16 KB page (4096 ints) are page-aligned; smaller ones are cache-line aligned.
    private const int PageAlignMinCount = 4096;
    private const int PageBytes = 16384;
    private const int CacheLineBytes = 128;

    private readonly int* _parent;
    private readonly int _count;
    private int _sets;

    public UnionFind( int n )
    {
        _count = n;
        _sets = n;

        if ( n > 0 )
        {
            nuint bytes = ( nuint ) n * sizeof( int );
            nuint alignment = n >= PageAlignMinCount ? ( nuint ) PageBytes : ( nuint ) CacheLineBytes;
            nuint allocBytes = (bytes + (alignment - 1)) & ~(alignment - 1);
            int* p = ( int* ) NativeMemory.AlignedAlloc( allocBytes, alignment );

            // All bytes 0xFF make every entry -1: each element starts as the root of a set of size one.
            NativeMemory.Fill( p, bytes, 0xFF );
            _parent = p;
        }
    }

    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    private static int ParentOrSelf( int index, int parent )
    {
        // A negative entry holds a set size, so its parent is the index itself.
        return parent ^ ((parent ^ index) & (parent >> 31));
    }

    ~UnionFind( )
    {
        if ( _parent != null )
        {
            NativeMemory.AlignedFree( _parent );
        }
    }

    public int Count
    {
        [MethodImpl( MethodImplOptions.AggressiveInlining )]
        get => _count;
    }

    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    public int Sets( ) => _sets;

    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    public int Parent( int x )
    {
        int p = _parent[x];

        // The finalizer frees _parent, so every method keeps the object alive until its last
        // access through the raw pointer, even if the caller drops its last reference meanwhile.
        GC.KeepAlive( this );

        return p < 0 ? x : p;
    }

    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    public int Find( int x )
    {
        int* p = _parent;
        int px = p[x];
        int r = ParentOrSelf( x, px );
        int pr = p[r];

        if ( pr >= 0 )
        {
            r = FindCompress( p, x, r, pr );
        }

        GC.KeepAlive( this );

        return r;
    }

    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    public bool Union( int a, int b )
    {
        // find both roots
        int* p = _parent;
        int pa = p[a];
        int pb = p[b];
        int ra = pa < 0 ? a : pa;
        int rb = pb < 0 ? b : pb;
        int sa = p[ra];
        int sb = p[rb];

        // sa & sb is negative only when both are, that is when ra and rb are already roots.
        if ( (sa & sb) >= 0 )
        {
            if ( sa >= 0 )
            {
                ra = FindCompress( p, a, ra, sa );
                sa = p[ra];
            }

            if ( sb >= 0 )
            {
                rb = FindCompress( p, b, rb, sb );
                sb = p[rb];
            }
        }

        if ( ra == rb )
        {
            GC.KeepAlive( this );

            return false;
        }

        // Link the smaller set under the larger one. Sizes are stored negated,
        // so the lower entry belongs to the larger set.
        int big = sa <= sb ? ra : rb;
        int small = sa <= sb ? rb : ra;
        p[big] = sa + sb;
        p[small] = big;
        _sets--; // this field access also keeps the object alive past the last pointer write

        return true;
    }

    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    public bool Connected( int a, int b )
    {
        int* p = _parent;
        int pa = p[a];
        int pb = p[b];
        int ra = pa < 0 ? a : pa;
        int rb = pb < 0 ? b : pb;
        int sa = p[ra];
        int sb = p[rb];

        // sa & sb is negative only when both are, that is when ra and rb are already roots.
        if ( (sa & sb) >= 0 )
        {
            if ( sa >= 0 )
            {
                ra = FindCompress( p, a, ra, sa );
            }

            if ( sb >= 0 )
            {
                rb = FindCompress( p, b, rb, sb );
            }
        }

        GC.KeepAlive( this );

        return ra == rb;
    }

    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    public int SetSize( int x )
    {
        int* p = _parent;
        int px = p[x];
        int r = ParentOrSelf( x, px );
        int pr = p[r];

        if ( pr >= 0 )
        {
            pr = p[FindSlow( p, x, r, pr )];
        }

        GC.KeepAlive( this );

        // pr is now the root's entry, which holds the set size negated.
        return -pr;
    }

    // Kept as a call where the caller is small and the slow path is rare.
    [MethodImpl( MethodImplOptions.NoInlining )]
    private static int FindSlow( int* p, int x, int parent, int gp ) => FindCompress( p, x, parent, gp );

    // The same steps, inlined. A call anywhere in a loop, even one that never runs, makes
    // RyuJIT keep the loop's variables on the stack instead of in registers.
    [MethodImpl( MethodImplOptions.AggressiveInlining )]
    private static int FindCompress( int* p, int x, int parent, int gp )
    {
        // gp is the root: only x needs a new parent
        int ggp = p[gp];
        if ( ggp < 0 )
        {
            p[x] = gp;

            return gp;
        }

        // walk up to the root
        int r = ggp;
        int next;
        while ( (next = p[r]) >= 0 )
        {
            r = next;
        }

        // point x, its parent and the rest of the path at the root
        p[x] = r;
        p[parent] = r;

        if ( ggp != r )
        {
            int cur = gp;
            int nxt = ggp;
            do
            {
                p[cur] = r;
                cur = nxt;
                nxt = p[cur];
            } while ( nxt != r );
        }

        return r;
    }
}
