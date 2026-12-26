using System;
using Unity.Collections;

namespace DLS.Kernel
{
    // One wake-up per stable operation ID, independent of traversal order. Timed regions own their remaining queue.
    public sealed class Calendar : IDisposable
    {
        struct Entry
        {
            internal int Rank;
            internal uint Generation;
            internal long Tick;
            internal bool Before(Entry other) => Tick<other.Tick || Tick==other.Tick && Rank<other.Rank;
        }

        struct Storage<T> where T:struct
        {
            NativeArray<T> initial;
            Pages<T> overflow;
            internal int Length { get; private set; }
            internal bool IsCreated => initial.IsCreated;
            internal Storage(int count)
            {
                initial=new NativeArray<T>(count,Allocator.Persistent);
                overflow=null;
                Length=count;
            }
            internal T this[int index]
            {
                get => index<initial.Length ? initial[index] : overflow[index-initial.Length];
                set
                {
                    if(index<initial.Length) initial[index]=value;
                    else overflow[index-initial.Length]=value;
                }
            }
            internal void Grow(int count)
            {
                if(count<=Length) return;
                (overflow??=new Pages<T>()).Reserve(count-initial.Length);
                Length=count;
            }
            internal void Dispose() => initial.Dispose();
        }

        Storage<Entry> heap;
        Storage<int> position;
        internal void Grow(int capacity)
        {
            heap.Grow(checked(capacity+1));
            position.Grow(capacity);
        }
        int count;
        public static int Live { get; private set; }

        public Calendar(int capacity)
        {
            position=new Storage<int>(capacity);
            try { heap=new Storage<Entry>(checked(capacity+1)); }
            catch { position.Dispose(); throw; }
            Live++;
        }

        public void Clear()
        {
            while(count>0) position[heap[count--].Rank]=0;
        }

        // Growth preserves heap order. Rebuild the reverse index only for
        // scheduled owners, including entries with equal deadlines.
        public void CopyActiveTo(Calendar larger)
        {
            if(larger.count!=0 || larger.position.Length<position.Length)
                throw new ArgumentException("Expected an empty calendar with sufficient capacity");
            for(int i=1;i<=count;i++) larger.Place(i,heap[i]);
            larger.count=count;
        }

        // SimpleDLS closes a single gap with its last child. The old entry
        // must disappear even when the editor immediately reuses its ID.
        public void RemoveAndMoveLast(int removed,int last)
        {
            if(count==0) return;
            int source=position[last];
            if(removed==last || source==0)
            {
                Schedule(removed,-1);
                return;
            }
            var moved=heap[source];
            Schedule(last,-1);
            Schedule(removed,moved.Tick,moved.Generation);
        }

        public int Count => count;
        internal int ActiveId(int index) => heap[index+1].Rank;

        void Place(int i,Entry entry)
        {
            heap[i]=entry;
            position[entry.Rank]=i;
        }

        public long Deadline(int rank)
        {
            int i=position[rank];
            return i==0 ? -1 : heap[i].Tick;
        }

        public void Schedule(int rank,long tick) => Schedule(rank,tick,0);

        public void Schedule(int rank,long tick,uint generation)
        {
            int i=position[rank];
            Entry item;
            if(tick<0)
            {
                if(i==0) return;
                position[rank]=0;
                item=heap[count--];
                if(i>count) return;
            }
            else
            {
                if(i==0) i=++count;
                else if(heap[i].Tick==tick && heap[i].Generation==generation) return;
                item=new Entry { Rank=rank,Tick=tick,Generation=generation };
            }
            while(i>1 && item.Before(heap[i/2]))
            {
                Place(i,heap[i/2]);
                i/=2;
            }
            while(i<=count/2)
            {
                int j=2*i;
                if(j<count && heap[j+1].Before(heap[j])) j++;
                if(!heap[j].Before(item)) break;
                Place(i,heap[j]);
                i=j;
            }
            Place(i,item);
        }

        public void Wake(long tick,Tree64 current,int[] ranks=null) => Wake(tick,current,ranks,null);

        // A removed section may be replaced under the same editor ID. A
        // deadline from its old incarnation must never wake the new owner.
        public void Wake(long tick,Tree64 current,int[] ranks,uint[] generations)
            => WakeCore(tick,current,ranks,generations,null);

        internal void WakePages(long tick,Tree64 current,Pages<uint> generations)
            => WakeCore(tick,current,null,null,generations);

        void WakeCore(long tick,Tree64 current,int[] ranks,uint[] generations,Pages<uint> pages)
        {
            while(count>0 && heap[1].Tick<=tick)
            {
                var entry=heap[1];
                int rank=entry.Rank;
                Schedule(rank,-1);
                if(generations!=null && generations[rank]!=entry.Generation ||
                   pages!=null && pages[rank]!=entry.Generation) continue;
                current.Mark(ranks==null ? rank : ranks[rank]);
            }
        }

        public void Dispose()
        {
            if(!heap.IsCreated) return;
            heap.Dispose();
            position.Dispose();
            Live--;
        }
    }
}
