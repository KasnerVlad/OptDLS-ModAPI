using System;
using Unity.Mathematics;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Unity.Collections;

[assembly: InternalsVisibleTo("DLS")]

namespace DLS.Kernel
{
    // A directory may grow, but references to allocated pages stay valid.
    // Reserving capacity does not enumerate live marks or scheduled timers.
    internal sealed class Pages<T>
    {
        readonly List<T[]> pages=new();
        internal void Reserve(int count)
        {
            while((long)pages.Count*64<count) pages.Add(new T[64]);
        }
        internal ref T this[int index] => ref pages[index>>6][index&63];
        internal void Clear()
        {
            foreach(var page in pages) Array.Clear(page,0,page.Length);
        }
    }

    public sealed class Tree64Layout
    {
        public readonly int Count, Size;
        public readonly int[] Offsets, Lengths;
        public readonly ulong[] Tails;

        public Tree64Layout(int count)
        {
            if (count < 0) throw new ArgumentOutOfRangeException(nameof(count));
            Count = count;
            int levels = 0;
            for (int n = count; n > 0; n = (n-1)/64+1)
            {
                levels++;
                if (n<=64) break;
            }
            Offsets = new int[levels];
            Lengths = new int[levels];
            Tails = new ulong[levels];
            for (int i=0;i<levels;i++)
            {
                Offsets[i] = Size;
                Tails[i] = ulong.MaxValue >> (63 - ((count-1)&63));
                count = Lengths[i] = (count-1)/64 + 1;
                Size += count;
            }
        }
    }

    public sealed class Tree64 : IDisposable
    {
        public Tree64Layout Layout;
        NativeArray<ulong> words;
        public static int Live { get; private set; }
        // In a one-level tree the single word is also the root. Keep it inline
        // so mark/take never cross a NativeArray boundary for a small plan.
        bool single;
        readonly Tree64Layout initial;
        Pages<ulong>[] overflow;
        ulong leafWord;
        public bool Empty => single ? leafWord==0 : Read(Layout.Lengths.Length-1,0)==0;

        // Original offsets stay fixed even when an additional root level
        // is required. Only the suffix of each level needs new storage.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        ulong Read(int level,int index)
        {
            if(overflow==null) return words[Layout.Offsets[level]+index];
            int n=level<initial.Lengths.Length ? initial.Lengths[level] : 0;
            return index<n ? words[initial.Offsets[level]+index] : overflow[level][index-n];
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        void Write(int level,int index,ulong value)
        {
            if(overflow==null) { words[Layout.Offsets[level]+index]=value; return; }
            int n=level<initial.Lengths.Length ? initial.Lengths[level] : 0;
            if(index<n) words[initial.Offsets[level]+index]=value;
            else overflow[level][index-n]=value;
        }

        internal void Grow(Tree64Layout layout)
        {
            if(layout.Count<=Layout.Count) return;
            if(layout.Count<=64) { Layout=layout; return; }
            bool occupied=!Empty;
            int depth=Layout.Lengths.Length;
            var extension=overflow;
            Array.Resize(ref extension,layout.Lengths.Length);
            for(int i=0;i<extension.Length;i++)
            {
                int n=i<initial.Lengths.Length ? initial.Lengths[i] : 0;
                if(layout.Lengths[i]>n)
                    (extension[i]??=new Pages<ulong>()).Reserve(layout.Lengths[i]-n);
            }
            overflow=extension;
            Layout=layout;
            if(single)
            {
                single=false;
                Write(0,0,leafWord);
                leafWord=0;
            }
            if(occupied) for(int i=depth;i<extension.Length;i++) Write(i,0,1);
        }

        public Tree64(Tree64Layout layout)
        {
            Layout = layout;
            initial=layout.Count<=64 ? EmptyLayout : layout;
            single = layout.Count<=64;
            if(!single) words = new NativeArray<ulong>(layout.Size,Allocator.Persistent);
            Live++;
        }

        static readonly Tree64Layout EmptyLayout=new(0);
        bool disposed;
        public void Dispose()
        {
            if(disposed) return;
            disposed=true;
            if(words.IsCreated) words.Dispose();
            Live--;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Mark(int rank)
        {
            if ((uint)rank >= Layout.Count) throw new ArgumentOutOfRangeException(nameof(rank));
            if(single) { leafWord |= 1UL<<rank; return; }
            MarkLevels(rank);
        }

        // A dense refresh has a known membership at every level. Avoid
        // propagating thousands of individual marks through identical parents.
        public void MarkAll()
        {
            if (Layout.Count==0) return;
            if (single) { leafWord=Layout.Tails[0]; return; }
            for(int level=0;level<Layout.Offsets.Length;level++)
            {
                int last=Layout.Lengths[level]-1;
                for(int i=0;i<last;i++) Write(level,i,ulong.MaxValue);
                Write(level,last,Layout.Tails[level]);
            }
        }

        // Dense restart after an ordered pass. The active rank count can
        // shrink while the tree retains its capacity for subsequent edits.
        public void MarkPrefix(int count)
        {
            if((uint)count>Layout.Count) throw new ArgumentOutOfRangeException(nameof(count));
            if(count==Layout.Count) { MarkAll(); return; }
            if(single)
            {
                leafWord=count==0 ? 0 : ulong.MaxValue>>(64-count);
                return;
            }
            for(int level=0;level<Layout.Offsets.Length;level++)
            {
                int at=0;
                int end=at+Layout.Lengths[level];
                int whole=at+(count>>6);
                for(;at<whole;at++) Write(level,at,ulong.MaxValue);
                int bits=count&63;
                if(bits!=0) Write(level,at++,ulong.MaxValue>>(64-bits));
                for(;at<end;at++) Write(level,at,0);
                count=(count>>6)+(bits==0 ? 0 : 1);
            }
        }

        void MarkLevels(int rank)
        {
            for (int level=0;level<Layout.Lengths.Length;level++)
            {
                int at=rank>>6;
                ulong old=Read(level,at);
                Write(level,at,old | 1UL << (rank & 63));
                if (old != 0) break;
                rank >>= 6;
            }
        }

        public static int FirstBit(ulong bits) => math.tzcnt(bits);

        public bool Contains(int rank) => ((single ? leafWord : Read(0,rank>>6)) & (1UL<<(rank&63)))!=0;

        // A structural edit may reassign a sparse subset of ranks. Remove
        // exactly the requested bit without consuming another ready operation.
        public bool Unmark(int rank)
        {
            if ((uint)rank>=Layout.Count) throw new ArgumentOutOfRangeException(nameof(rank));
            ulong bit=1UL<<rank;
            if(single)
            {
                bool present=(leafWord & bit)!=0;
                leafWord &= ~bit;
                return present;
            }
            int leaf=rank>>6;
            ulong word=Read(0,leaf);
            if((word & bit)==0) return false;
            Write(0,leaf,word &= ~bit);
            if(word==0) ClearParents(leaf);
            return true;
        }

        public int FirstChunk()
        {
            if(single) return leafWord==0 ? -1 : 0;
            if (Empty) return -1;
            int index = 0;
            for (int level=Layout.Offsets.Length-1;level>0;level--)
                index = (index<<6) + math.tzcnt(Read(level,index));
            return index;
        }

        // Read the minimum without consuming a mark in a merged schedule.
        public int FirstRank()
        {
            int chunk=FirstChunk();
            return chunk<0 ? -1 : (chunk<<6)+FirstBit(single ? leafWord : Read(0,chunk));
        }

        // Skip the exhausted suffix of each word via its parent, then
        // descend to the first occupied leaf. The caller handles wraparound.
        public int FirstAtOrAfter(int rank)
        {
            if((uint)rank>=Layout.Count) return -1;
            if(single)
            {
                ulong tail=leafWord & (ulong.MaxValue<<rank);
                return tail==0 ? -1 : FirstBit(tail);
            }
            for(int level=0;level<Layout.Offsets.Length;level++)
            {
                int word=rank>>6;
                if(word>=Layout.Lengths[level]) return -1;
                ulong bits=Read(level,word) & (ulong.MaxValue<<(rank&63));
                if(bits!=0)
                {
                    int index=(word<<6)+FirstBit(bits);
                    while(level>0)
                        index=(index<<6)+FirstBit(Read(--level,index));
                    return index;
                }
                rank=word+1;
            }
            return -1;
        }

        public bool Full(int chunk) => single ? leafWord==Layout.Tails[0] : Read(0,chunk) ==
            (chunk == Layout.Lengths[0]-1 ? Layout.Tails[0] : ulong.MaxValue);

        public bool Pending(int chunk) => single ? leafWord!=0 : Read(0,chunk) != 0;

        // Transfer a whole leaf to the consumer. The caller owns every bit
        // returned, including bits it has not yet processed.
        public ulong TakeChunk(int chunk)
        {
            if (Layout.Count==0 || (uint)chunk >= Layout.Lengths[0]) throw new ArgumentOutOfRangeException(nameof(chunk));
            ulong mask=single ? leafWord : Read(0,chunk);
            if(single) leafWord=0;
            else if(mask!=0)
            {
                Write(0,chunk,0);
                ClearParents(chunk);
            }
            return mask;
        }

        // When full, the caller advances sequentially. Changes to later bits are
        // idempotent and earlier ranks are directed to the next tree.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Take(int chunk, int sequential = -1)
        {
            if(!single) return TakeLevels(chunk,sequential);
            int index=sequential>=0 ? sequential : math.tzcnt(leafWord);
            leafWord &= leafWord-1;
            return index;
        }

        int TakeLevels(int chunk,int sequential)
        {
            ulong leaf = Read(0,chunk);
            int bit = sequential >= 0 ? sequential : math.tzcnt(leaf);
            Write(0,chunk,leaf &= leaf-1);
            if (leaf == 0) ClearParents(chunk);
            return (chunk<<6)+bit;
        }

        void ClearParents(int child)
        {
            for (int level=1;level<Layout.Offsets.Length;level++)
            {
                int at=child>>6;
                ulong parent = Read(level,at) & ~(1UL << (child&63));
                Write(level,at,parent);
                if (parent != 0) break;
                child >>= 6;
            }
        }
    }
}
