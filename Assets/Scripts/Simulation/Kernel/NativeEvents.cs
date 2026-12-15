using System;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Mathematics;

namespace DLS.Kernel
{
    public sealed unsafe partial class NativeLogic
    {
        // Each topologically sorted group owns a rank. A route marks one lane
        // at that rank. Scalar and packed code share a single sparse frontier.
        struct Route
        {
            public int Rank;
            public ulong Mask;
        }
        NativeArray<int> starts,levels;
        NativeArray<Route> routes;
        NativeArray<ulong> tree;
        public static bool Events=true;
        public int LastRanks { get; private set; }
        public int LastLanes { get; private set; }

        struct Frontier
        {
            public int* Starts,Levels,Left,Right;
            public byte* Runs;
            public int Depth,Ranks,Lanes,ScanLength;
            public Route* Routes;
            public ulong* Tree;

            public void Mark(int index)
            {
                for(int level=0;level<Depth;level++)
                {
                    int at=Levels[level]+(index>>6);
                    ulong word=Tree[at];
                    Tree[at]=word|(1UL<<(index&63));
                    if(word!=0) break;
                    index>>=6;
                }
            }

            public void Notify(int slot,Instruction* ops,PackedWord* words)
            {
                for(int i=Starts[slot];i<Starts[slot+1];i++)
                {
                    var r=Routes[i];
                    if(r.Mask!=0) words[ops[r.Rank].A].Current|=r.Mask;
                    Mark(r.Rank);
                }
            }

            public int Take()
            {
                if(Tree[Levels[Depth-1]]==0) return -1;
                int index=0;
                for(int i=Depth-1;i>=0;i--)
                    index=(index<<6)+math.tzcnt(Tree[Levels[i]+index]);
                int rank=index;
                for(int i=0;i<Depth;i++)
                {
                    int at=Levels[i]+(index>>6);
                    Tree[at]&=~(1UL<<(index&63));
                    if(Tree[at]!=0) break;
                    index>>=6;
                }
                return rank;
            }
        }

        Frontier Scan() => !run.IsCreated ? default : new Frontier
        {
            Left=(int*)left.GetUnsafeReadOnlyPtr(),Right=(int*)right.GetUnsafeReadOnlyPtr(),
            Runs=(byte*)run.GetUnsafeReadOnlyPtr()
        };

        Frontier Bind() => !tree.IsCreated ? Scan() : new Frontier
        {
            Depth=levels.Length,Levels=(int*)levels.GetUnsafeReadOnlyPtr(),Tree=(ulong*)tree.GetUnsafePtr(),
            Starts=(int*)starts.GetUnsafeReadOnlyPtr(),Routes=(Route*)routes.GetUnsafeReadOnlyPtr()
        };

        void CompileEvents(Instruction[] ops,int size)
        {
            // Up to two scalar leaves: the overhead of notifying individual
            // ranks exceeded a straight scan on the short data paths in MainTest.
            // Packed groups retain sparse lane propagation at every width.
            if(!Events || count<=128 && !groups.IsCreated) return;
            var offsets=new int[checked(size+1)];
            var owner=new int[size];
            for(int i=0;i<count;i++)
            {
                if(ops[i].Kind==Logic.Packed) continue;
                if(owner[ops[i].Dest]!=0) return;
                owner[ops[i].Dest]=i+1;
            }
            for(int i=0;i<count;i++)
            {
                if(ops[i].Kind==Logic.Packed) continue;
                if(owner[ops[i].A]>i || owner[ops[i].B]>i) return;
                offsets[ops[i].A+1]++;
                if(ops[i].A!=ops[i].B) offsets[ops[i].B+1]++;
            }
            for(int i=1;i<offsets.Length;i++) offsets[i]=checked(offsets[i]+offsets[i-1]);
            starts=new NativeArray<int>(offsets,Allocator.Persistent);
            routes=new NativeArray<Route>(offsets[size],Allocator.Persistent);
            var layout=new Tree64Layout(count);
            levels=new NativeArray<int>(layout.Offsets,Allocator.Persistent);
            tree=new NativeArray<ulong>(layout.Size,Allocator.Persistent);
            var frontier=Bind();
            for(int rank=0;rank<count;rank++)
            {
                bool packed=ops[rank].Kind==Logic.Packed;
                int n=packed ? ops[rank].B : 1;
                frontier.Mark(rank);
                if(packed)
                {
                    var word=groups[ops[rank].A];
                    word.Current=ulong.MaxValue>>(64-n);
                    groups[ops[rank].A]=word;
                }
                for(int k=0;k<n;k++)
                {
                    var op=ops[packed ? rank+1+k : rank];
                    var r=new Route { Rank=rank,Mask=packed ? 1UL<<k : 0 };
                    routes[offsets[op.A]++]=r;
                    if(op.A!=op.B) routes[offsets[op.B]++]=r;
                }
                if(packed) rank+=n;
            }
        }

        static void RunEvents(Instruction* ops,uint* state,PackedWord* words,Frontier* queue)
        {
            int rank;
            while((rank=queue->Take())>=0)
            {
                queue->Ranks++;
                var op=ops[rank];
                if(op.Kind!=Logic.Packed)
                {
                    uint result=op.Compute(state[op.A],state[op.B]);
                    if(state[op.Dest]!=result)
                    {
                        state[op.Dest]=result;
                        queue->Notify(op.Dest,ops,words);
                    }
                    continue;
                }
                ref var group=ref words[op.A];
                ulong valid=ulong.MaxValue>>(64-op.B);
                ulong mask=group.Current & valid;
                queue->Lanes+=math.countbits(mask);
                ulong a=ReadWord(op.Shift,state,words), b=ReadWord((int)op.Mask,state,words);
                if(op.Shift==0 || op.Mask==0)
                    while(mask!=0)
                    {
                        int bit=math.tzcnt(mask);
                        var item=ops[rank+1+bit];
                        if(op.Shift==0) a|=(ulong)(state[item.A]&1)<<bit;
                        if(op.Mask==0) b|=(ulong)(state[item.B]&1)<<bit;
                        mask&=mask-1;
                    }
                ulong changed=group.Apply(ops[rank+1].Kind,a,b,valid);
                while(changed!=0)
                {
                    int bit=math.tzcnt(changed);
                    int dest=ops[rank+1+bit].Dest;
                    state[dest]=(uint)(group.Values>>bit)&1;
                    queue->Notify(dest,ops,words);
                    changed&=changed-1;
                }
            }
        }
    }
}
