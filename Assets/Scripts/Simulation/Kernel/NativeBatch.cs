using System;
using System.Threading;
using Unity.Burst;
using Unity.Collections.LowLevel.Unsafe;

namespace DLS.Kernel
{
    public sealed unsafe partial class NativeLogic
    {
        // This entry point is restricted to an entire acyclic, single-driver
        // circuit. Inputs are frozen for the batch by the host. No clock,
        // callback, timer, conflict, delayed write or audio can be in the plan.
        struct Batch
        {
            public int* Random,Stop;
            public int I,J,Limit,Done;
            public uint Last;
        }
        public bool CanBatch => tree.IsCreated;

        public int RunTicks(bool burst,int limit,int[] table,ref int i,ref int j,ref int requests,out uint last)
            => RunTicks(burst,limit,table,ref i,ref j,ref requests,out last,false);

        public int RunTicks(bool burst,int limit,int[] table,ref int i,ref int j,ref int requests,out uint last,bool scan)
        {
            if(!CanBatch || table.Length!=56 || i<0 || i>55 || j<0 || j>55 || limit<1 || limit>256)
                throw new ArgumentException();
            var ops=(Instruction*)code.GetUnsafeReadOnlyPtr();
            var state=(uint*)slots.GetUnsafePtr();
            var words=groups.IsCreated ? (PackedWord*)groups.GetUnsafePtr() : null;
            var frontier=ForExecution(scan);
            if(frontier.Depth==0) frontier.ScanLength=count;
            fixed(int* random=table)
            fixed(int* stop=&requests)
            {
                var batch=new Batch { Random=random,Stop=stop,I=i,J=j,Limit=limit };
                if(burst) BurstExecuted=DispatchBatch(ops,state,words,&frontier,&batch)!=0;
                else { Iterate(ops,state,words,&frontier,&batch); BurstExecuted=false; }
                i=batch.I;
                j=batch.J;
                last=batch.Last;
                LastRanks=frontier.Ranks;
                LastLanes=frontier.Lanes;
                return batch.Done;
            }
        }

        [BurstCompile(CompileSynchronously=true)]
        static int DispatchBatch(Instruction* ops,uint* state,PackedWord* words,Frontier* frontier,Batch* batch)
        {
            int native=1;
            Managed(ref native);
            Iterate(ops,state,words,frontier,batch);
            return native;
        }

        static void Iterate(Instruction* ops,uint* state,PackedWord* words,Frontier* queue,Batch* batch)
        {
            do
            {
                // Same subtractive RNG stream as SimulationRandom.Next. Each
                // completed tick advances once, including an empty frontier.
                if(++batch->I==56) batch->I=1;
                if(++batch->J==56) batch->J=1;
                int x=batch->Random[batch->I]-batch->Random[batch->J];
                if(x==int.MaxValue) x--;
                if(x<0) x+=int.MaxValue;
                batch->Random[batch->I]=x;
                batch->Last=(uint)x;
                if(queue->Depth>0) RunEvents(ops,state,words,queue);
                else if(batch->Done==0) Evaluate(ops,queue->ScanLength,state,words,queue);
                batch->Done++;
            } while(batch->Done<batch->Limit && Volatile.Read(ref batch->Stop[0])==0);
        }
    }
}
