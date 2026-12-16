using System;
using System.Diagnostics;
using System.IO;
using DLS.Kernel;

namespace DLS.Simulation
{
    static class MaskProbe
    {
        internal static bool Active;
        static readonly long[,] occupancy=new long[65,65];
        static readonly long[,] batches=new long[3,65];
        static readonly int[] epochs=new int[65536];
        static readonly ulong[] destinations=new ulong[65536];
        static readonly long[] requests=new long[3], unique=new long[3];
        static int epoch;
        static long steps,groupCalls;
        internal static void Step(int rank) { epoch++; steps++; }
        internal static void Group(int count) { groupCalls++; steps+=count-1; }
        static int Bits(ulong mask)
        {
            int n=0;
            while(mask!=0) { n++; mask&=mask-1; }
            return n;
        }
        internal static void Leaf(ulong mask,int valid) => occupancy[valid,Bits(mask)]++;
        internal static void Request(int rank,bool defer,int current)
        {
            if(current<0 || epoch==0) return;
            int leaf=rank>>6;
            int kind=defer?2:leaf==current?0:1;
            if(leaf>=32768) throw new InvalidOperationException("Expand probe capacity");
            int at=leaf+(defer?32768:0);
            requests[kind]++;
            ulong bit=1UL<<rank;
            if(epochs[at]!=epoch) { epochs[at]=epoch; destinations[at]=0; }
            ulong old=destinations[at];
            if((old&bit)!=0) return;
            unique[kind]++;
            int n=Bits(old);
            if(n>0) batches[kind,n]--;
            batches[kind,n+1]++;
            destinations[at]=old|bit;
        }
        internal static void Save(string dir)
        {
            using(var f=new StreamWriter(Path.Combine(dir,"occupancy.csv")))
            {
                f.WriteLine("capacity,ready_at_entry,visits");
                for(int i=1;i<=64;i++) for(int j=1;j<=i;j++)
                    if(occupancy[i,j]!=0) f.WriteLine($"{i},{j},{occupancy[i,j]}");
            }
            using(var f=new StreamWriter(Path.Combine(dir,"batches.csv")))
            {
                f.WriteLine("queue,distinct_targets,count");
                for(int k=0;k<3;k++) for(int i=1;i<=64;i++)
                    if(batches[k,i]!=0) f.WriteLine($"{k},{i},{batches[k,i]}");
            }
            using(var f=new StreamWriter(Path.Combine(dir,"requests.csv")))
            {
                f.WriteLine("queue,requests,unique_in_batch");
                for(int k=0;k<3;k++) f.WriteLine($"{k},{requests[k]},{unique[k]}");
            }
            File.WriteAllText(Path.Combine(dir,"work.csv"),$"steps,group_calls\n{steps},{groupCalls}\n");
        }

        const int Cases=256;
        const int Iterations=16384;
        static ulong Run(Tree64 tree,int[] ranks,ulong[] masks,int[] leaves,int count,int mode)
        {
            ulong hash=1;
            for(int i=0;i<Iterations;i++)
            {
                int j=i&(Cases-1), leaf=leaves[j], start=j*count;
                if(mode==0 || (mode==3 && count<=32))
                    for(int k=0;k<count;k++) tree.Mark(ranks[start+k]);
                else if(mode==1 || mode==3)
                {
                    ulong m=0;
                    for(int k=0;k<count;k++) m|=1UL<<ranks[start+k];
                    tree.MarkMask(leaf,m);
                }
                else tree.MarkMask(leaf,masks[j]);
                int actual=tree.FirstChunk();
                ulong result=tree.TakeChunk(actual);
                if(actual!=leaf || result!=masks[j] || !tree.Empty) throw new InvalidDataException("queue");
                hash=unchecked((hash^result)*1099511628211UL);
            }
            return hash;
        }

        static ulong Eval(ulong[] masks,ulong[] a,ulong[] b,int mode)
        {
            ulong value=0,hash=1;
            for(int i=0;i<Iterations;i++)
            {
                int j=i&(Cases-1);
                ulong ready=masks[j], left=a[j],right=b[j];
                if(mode==0)
                {
                    while(ready!=0)
                    {
                        ulong bit=ready & unchecked(0UL-ready);
                        if((left&right&bit)!=0) value&=~bit;
                        else value|=bit;
                        ready&=ready-1;
                    }
                }
                else value=(value&~ready)|(~(left&right)&ready);
                hash=unchecked((hash^value)*1099511628211UL);
            }
            return hash;
        }
        internal static void Bench(string dir)
        {
            var rng=new Random(150);
            using var f=new StreamWriter(Path.Combine(dir,"masks.csv")){AutoFlush=true};
            f.WriteLine("active,mode,rep,iterations,ticks,frequency,hash");
            using var tree=new Tree64(new Tree64Layout(16384));
            foreach(int size in new[]{1,7,63,64,65,127,128,129,4097,16385})
            {
                using var test=new Tree64(new Tree64Layout(size));
                for(int leaf=0;leaf<test.Layout.Lengths[0];leaf++)
                {
                    test.MarkMask(leaf,0);
                    test.MarkMask(leaf,0x5555555555555555UL);
                    test.MarkMask(leaf,0xaaaaaaaaaaaaaaaaUL);
                    test.MarkMask(leaf,ulong.MaxValue);
                }
                for(int i=0;i<size;i++)
                    if(test.Take(test.FirstChunk())!=i) throw new InvalidDataException("tail or order");
                if(!test.Empty) throw new InvalidDataException("empty");
            }
            foreach(int count in new[]{1,2,3,4,7,8,12,16,24,31,32,33,40,48,56,63,64})
            {
                var ranks=new int[Cases*count];
                var masks=new ulong[Cases];
                var leaves=new int[Cases];
                var a=new ulong[Cases];
                var b=new ulong[Cases];
                var perm=new int[64];
                for(int k=0;k<64;k++) perm[k]=k;
                ulong Word()=>((ulong)rng.Next()<<33)^((ulong)rng.Next()<<2)^(uint)rng.Next(4);
                for(int j=0;j<Cases;j++)
                {
                    a[j]=Word();
                    b[j]=Word();
                    int leaf=leaves[j]=rng.Next(256);
                    for(int k=0;k<count;k++)
                    {
                        int p=rng.Next(k,64);
                        (perm[k],perm[p])=(perm[p],perm[k]);
                        ranks[j*count+k]=64*leaf+perm[k];
                        masks[j]|=1UL<<perm[k];
                    }
                }
                var queue=Run(tree,ranks,masks,leaves,count,0);
                var nand=Eval(masks,a,b,0);
                for(int rep=-2;rep<12;rep++)
                for(int visit=0;visit<6;visit++)
                {
                    int mode=(rep+visit+6)%6;
                    long start=Stopwatch.GetTimestamp();
                    ulong hash=mode<4 ? Run(tree,ranks,masks,leaves,count,mode) : Eval(masks,a,b,mode-4);
                    long time=Stopwatch.GetTimestamp()-start;
                    if(hash!=(mode<4?queue:nand)) throw new InvalidDataException("hash");
                    if(rep>=0) f.WriteLine($"{count},{mode},{rep},{Iterations},{time},{Stopwatch.Frequency},{hash:x16}");
                }
            }
        }
    }
}
