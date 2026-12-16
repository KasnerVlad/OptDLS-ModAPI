using System;
using DLS.Description;
using DLS.Kernel;

namespace DLS.Simulation
{
    internal sealed partial class EventPlan
    {
        internal static bool ShortRoutes=Array.IndexOf(Environment.GetCommandLineArgs(),"-noShortRoutes")<0;
        internal static bool BitPrograms=Array.IndexOf(Environment.GetCommandLineArgs(),"-noBitPrograms")<0;
        internal static bool LaneGroups=Array.IndexOf(Environment.GetCommandLineArgs(),"-noLaneGroups")<0;
        internal long Bypassed, BitSteps, GroupCalls, GroupLanes;
        internal static bool ArrangeBits=Array.IndexOf(Environment.GetCommandLineArgs(),"-noArrangeBits")<0;
        internal static bool FanoutRoutes=Array.IndexOf(Environment.GetCommandLineArgs(),"-noFanoutRoutes")<0;
        internal int MovedBits;
        internal long BranchCopies;
        bool shortcuts;
        SimPin[] forkStack;

        // A transparent port owns exactly one write and exactly one read.
        // Preserve its ABI value and immediate source even when the scheduler
        // skips the corresponding boundary. Rank checks forbid crossing ticks.
        void CompileTransfers(bool ordered=false)
        {
            bool safe=!snapshot && noCallbacks && order==null;
            shortcuts=safe && ShortRoutes;
            int forks=0;
            for(int i=code.Length-1;i>=0;i--)
            {
                var op=code[i];
                op.BitTable=-1;
                op.GroupEnd=0;
                if(op.Boundary)
                {
                    foreach(var port in op.Write)
                    {
                        port.Through=false;
                        var targets=port.ConnectedTargetPins;
                        if(!shortcuts || op.Chip==root || port.numInputConnections!=1 ||
                           targets.Length==0 || (!FanoutRoutes && targets.Length>1) || port.DrivesConflict) continue;
                        port.Through=true;
                        foreach(var target in targets)
                            if(target.numInputConnections!=1 || target.Consumer<=i || target.Width!=port.Width)
                            { port.Through=false; break; }
                        if(port.Through && targets.Length>1) forks+=targets.Length;
                    }
                    continue;
                }
                if(shortcuts) foreach(var pin in op.Read) pin.Through=false;
                if(!safe || !BitPrograms || op.RequiresTick || op.Native!=null ||
                   op.Write.Length!=1 || op.Write[0].Width!=1 || op.Read.Length is <1 or >2 ||
                   op.Read[0].Width!=1 || (op.Read.Length==2 && op.Read[1].Width!=1)) continue;

                // Table rows in bit order 00,10,01,11. Only functions proven
                // insensitive to Z metadata can use the binary kernel.
                var table=op.Chip.Template?.Table;
                if(op.Region!=null && table?.zPolicy=="data" && table.zMasks==null)
                    op.BitTable=table.values[0] & (op.Read.Length==1?3:15);
                else if(op.Region==null && op.Chip.ChipType==ChipType.Nand)
                    op.BitTable=7;
            }
            if(forks>0 && (forkStack==null || forkStack.Length<forks)) forkStack=new SimPin[forks];
            transitions=null;
            if(!safe || !BitPrograms || !LocalLeaves) return;
            if(ordered && ArrangeBits && code.Length>64) ArrangeIndependentBits();
            if(ordered && Graph!=null && FeedbackPrograms) CompileFeedback();
            if(code.Length<=64) return;
            if(!LaneGroups) return;
            int end=0;
            for(int i=code.Length-1;i>=0;i--)
            {
                var op=code[i];
                if(op.BitTable<0 || op.Write[0].DrivesConflict) continue;
                // Any intermediate consumer ends the run. Increasing transparent
                // routes can only go farther, never back into these lanes.
                if(i+1>=code.Length || code[i+1].GroupEnd==0 ||
                   code[i+1].BitTable!=op.BitTable || code[i+1].Read.Length!=op.Read.Length ||
                   (i>>6)!=((i+1)>>6)) end=i+1;
                foreach(var target in op.Write[0].ConnectedTargetPins)
                    end=Math.Min(end,target.Consumer);
                if(end>i) op.GroupEnd=end;
            }
        }

        // A window ends before the first possible reader of any result.
        // No callbacks, conflicts, clocks or boundary operations may move.
        // Change only the compiled order, never the editor's child order.
        void ArrangeIndependentBits()
        {
            Span<int> counts=stackalloc int[32];
            int Key(Op op) => op.BitTable+16*(op.Read.Length-1);
            for(int first=0;first<code.Length;)
            {
                int end=first, limit=Math.Min(code.Length,(first|63)+1);
                while(end<limit)
                {
                    var op=code[end];
                    if(op.BitTable<0 || op.Write[0].DrivesConflict) break;
                    int stop=limit;
                    foreach(var dest in op.Write[0].ConnectedTargetPins) stop=Math.Min(stop,dest.Consumer);
                    if(stop<=end) break;
                    limit=stop;
                    end++;
                }
                if(end-first>=8)
                {
                    counts.Clear();
                    int original=0;
                    for(int i=first;i<end;)
                    {
                        int k=Key(code[i]), j=i+1;
                        while(j<end && Key(code[j])==k) j++;
                        if(j-i>=8) original+=j-i;
                        counts[k]+=j-i;
                        i=j;
                    }
                    int total=0, at=first;
                    for(int k=0;k<counts.Length;k++)
                    {
                        int count=counts[k];
                        if(count>=8) total+=count;
                        counts[k]=at;
                        at+=count;
                    }
                    if(total>original)
                    {
                        for(int i=first;i<end;i++) spare[counts[Key(code[i])]++]=code[i];
                        for(int i=first;i<end;i++)
                        {
                            var op=code[i]=spare[i];
                            if(op.Rank!=i) MovedBits++;
                            op.Chip.Entry=i;
                            SetRank(op,i);
                        }
                        reindexChildren=true;
                    }
                }
                first=Math.Max(end,first+1);
            }
        }

        void ForwardThrough(SimPin port)
        {
            int pending=0;
            while(true)
            {
                port.SentValue=port.State;
                var targets=port.ConnectedTargetPins;
                if(targets.Length==1)
                {
                    var target=targets[0];
                    uint prior=target.State;
                    target.Copy(port);
                    Bypassed++;
                    Links++;
                    if(prior!=target.State)
                    {
                        if(target.Through && target.Sent) { port=target; continue; }
                        Mark(target.Consumer,port.Consumer,false);
                    }
                }
                else
                {
                    foreach(var target in targets)
                    {
                        uint prior=target.State;
                        target.Copy(port);
                        Bypassed++;
                        BranchCopies++;
                        Links++;
                        if(prior==target.State) continue;
                        if(target.Through && target.Sent) forkStack[pending++]=target;
                        else Mark(target.Consumer,port.Consumer,false);
                    }
                }
                if(pending==0) return;
                port=forkStack[--pending];
                forkStack[pending]=null;
            }
        }

        internal static bool FeedbackPrograms=Array.IndexOf(Environment.GetCommandLineArgs(),"-noTransitions")<0;
        internal long TransitionSteps, TransitionCalls;
        struct Transition
        {
            internal SimPin A,B,Output;
            internal int Table,End;
        }
        Transition[] transitions;

        // Compile contiguous parts of a feedback component. The live pin slots
        // are the memory of the circuit. No convergence pass or clock inference.
        void CompileFeedback()
        {
            bool Eligible(Op op) => op.BitTable>=0 && op.Region==null &&
                op.Read.Length==2 && !op.Write[0].DrivesConflict;
            for(int first=0;first<code.Length;)
            {
                var head=code[first];
                if(!Eligible(head)) { first++; continue; }
                int component=Graph.ComponentOf(head.GraphId);
                int end=first+1, limit=Math.Min(code.Length,(first|63)+1);
                while(end<limit && Eligible(code[end]) && Graph.ComponentOf(code[end].GraphId)==component) end++;
                if(end-first>1)
                {
                    transitions??=new Transition[code.Length];
                    for(int rank=first;rank<end;rank++)
                    {
                        var op=code[rank];
                        transitions[rank]=new Transition { A=op.Read[0],B=op.Read[1],
                            Output=op.Write[0],Table=op.BitTable,End=end };
                    }
                }
                first=end;
            }
        }

        int RunFeedback(int rank)
        {
            int steps=0;
            TransitionCalls++;
            while(true)
            {
                ref var ins=ref transitions[rank];
                steps++;
                int index=(int)((ins.A.State&1) | ((ins.B.State&1)<<1));
                var output=ins.Output;
                output.State=(uint)(ins.Table>>index)&1;
                if(!output.Sent || output.State!=output.SentValue)
                {
                    output.Sent=true;
                    output.SentValue=output.State;
                    foreach(var target in output.ConnectedTargetPins)
                    {
                        Links++;
                        uint before=target.State;
                        if(target.Driver!=null)
                        {
                            target.State=output.State;
                            Mark(target.Consumer,rank,false);
                        }
                        else
                        {
                            target.Copy(output);
                            if(before==target.State) continue;
                            if(shortcuts && target.Through && rank<target.Consumer && target.Sent) ForwardThrough(target);
                            else Mark(target.Consumer,rank,false);
                        }
                    }
                }
                // Re-read the ready mask after each publication. Earlier
                // ranks were sent to next by Mark, later wakes join this run.
                if(ready==0) break;
                int following=(activeChunk<<6)+Tree64.FirstBit(ready);
                if(following>=ins.End) break;
                ready&=ready-1;
                rank=following;
            }
            TransitionSteps+=steps;
            BitSteps+=steps;
            return steps;
        }

        static uint BitIndex(Op op) => (op.Read[0].State & 1u) |
            (op.Read.Length==2 ? (op.Read[1].State & 1u)<<1 : 0u);

        void StoreBit(Op op,uint value)
        {
            BitSteps++;
            if(op.Region==null) op.Write[0].State=value;
            else op.Region.CommitBit(value);
        }

        // Evaluate a run of ready output lanes, then publish in original
        // order. No allocations and no evaluation of absent lanes.
        void RunGroup(int rank,int count,int function)
        {
            ulong a=0,b=0;
            for(int j=0;j<count;j++)
            {
                uint pair=BitIndex(code[rank+j]);
                a|=(ulong)(pair&1)<<j;
                b|=(ulong)(pair>>1)<<j;
            }
            ulong result=0;
            if((function&1)!=0) result|=~a & ~b;
            if((function&2)!=0) result|=a & ~b;
            if((function&4)!=0) result|=~a & b;
            if((function&8)!=0) result|=a & b;
            GroupCalls++;
            GroupLanes+=count;
            for(int j=0;j<count;j++)
            {
                var op=code[rank+j];
                StoreBit(op,(uint)(result>>j)&1u);
                Forward(op,false);
            }
        }
    }
}
