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
            feedback=null;
            bool safe=!snapshot && noCallbacks && order==null;
            shortcuts=safe && ShortRoutes;
            int forks=0;
            for(int i=codeCount-1;i>=0;i--)
            {
                var op=code[i];
                op.BitTable=-1;
                op.GroupEnd=op.FeedbackEnd=0;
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
            hasFeedback=false;
            if(!safe || !BitPrograms || !LocalLeaves) return;
            if(ordered && ArrangeBits && codeCount>64) ArrangeIndependentBits();
            if(ordered && Graph!=null && FeedbackPrograms) CompileFeedback();
            if(codeCount<=64) return;
            if(!LaneGroups) return;
            int end=0;
            for(int i=codeCount-1;i>=0;i--)
            {
                var op=code[i];
                if(op.BitTable<0 || op.Write[0].DrivesConflict) continue;
                // Any intermediate consumer ends the run. Increasing transparent
                // routes can only go farther, never back into these lanes.
                if(i+1>=codeCount || code[i+1].GroupEnd==0 ||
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
            for(int first=0;first<codeCount;)
            {
                int end=first, limit=Math.Min(codeCount,(first|63)+1);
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
        bool hasFeedback;
        internal static bool FeedbackTables=Array.IndexOf(Environment.GetCommandLineArgs(),"-primitiveTransitions")<0;
        internal static bool BoundFeedback=Array.IndexOf(Environment.GetCommandLineArgs(),"-noBoundFeedback")<0;
        FeedbackBit[] feedback;

        void FlushFeedback()
        {
            if(feedback==null) return;
            foreach(var region in regions) region.FlushBit();
        }

        // Immutable bindings for this schedule. Pin values and LUT samples
        // remain in their original instance, including on entry mid-run.
        readonly struct FeedbackBit
        {
            internal readonly SimPin A,B,Output;
            internal readonly SimPin[] Targets;
            internal readonly Region.BitSample Sample;
            internal readonly int Function,Parent,Source;

            internal FeedbackBit(Op op)
            {
                A=op.Read[0];
                B=op.Read.Length==2 ? op.Read[1] : null;
                Output=op.Write[0];
                Targets=Output.ConnectedTargetPins;
                Sample=op.Region?.BindBit();
                Function=op.BitTable;
                Parent=Source=0;
                if(Sample!=null && op.Chip.Closed)
                {
                    var def=op.Chip.Template;
                    var address=def.Ports[def.OutputDrivers[0]];
                    Parent=address[0];
                    Source=address[1];
                }
            }
        }

        // Compile consecutive operations of one SCC, within one queue leaf.
        // Keep the exclusive end on each participating op so a sparse wake can
        // enter at any rank. Do not allocate a second operand table per rank.
        void CompileFeedback()
        {
            bool Eligible(Op op) => op.BitTable>=0 && !op.Write[0].DrivesConflict &&
                (FeedbackTables || op.Region==null && op.Read.Length==2);
            int count=0;
            for(int first=0;first<codeCount;)
            {
                var head=code[first];
                if(!Eligible(head)) { first++; continue; }
                int component=Graph.ComponentOf(head.GraphId);
                int end=first+1, limit=Math.Min(codeCount,(first|63)+1);
                while(end<limit && Eligible(code[end]) && Graph.ComponentOf(code[end].GraphId)==component) end++;
                if(end-first>1)
                {
                    hasFeedback=true;
                    count+=end-first;
                    for(int rank=first;rank<end;rank++) code[rank].FeedbackEnd=end;
                }
                first=end;
            }
            if(!BoundFeedback || count==0) return;
            feedback=new FeedbackBit[count];
            int slot=0;
            for(int i=0;i<codeCount;i++)
            {
                var op=code[i];
                if(op.FeedbackEnd==0) continue;
                op.FeedbackIndex=slot;
                feedback[slot++]=new FeedbackBit(op);
            }
        }

        int RunBoundFeedback(Op op)
        {
            int end=op.FeedbackEnd,rank=op.Rank,steps=0;
            int offset=op.FeedbackIndex-rank;
            TransitionCalls++;
            while(true)
            {
                ref readonly var bit=ref feedback[offset+rank];
                uint a=bit.A.State,b=bit.B==null ? 0 : bit.B.State;
                uint value=(uint)(bit.Function>>(int)((a&1)|((b&1)<<1)))&1;
                var output=bit.Output;
                var sample=bit.Sample;
                if(sample!=null)
                {
                    long now=Simulator.simulationFrame;
                    if(sample.First<0) sample.First=now;
                    sample.Last=now;
                    sample.A=a;
                    sample.B=b;
                    if(sample.Closed)
                    {
                        output.latestSourceParentChipID=bit.Parent;
                        output.latestSourceID=bit.Source;
                    }
                }
                output.State=value;
                steps++;
                if(!output.Sent || value!=output.SentValue)
                {
                    output.Sent=true;
                    output.SentValue=value;
                    Links+=bit.Targets.Length;
                    foreach(var target in bit.Targets)
                    {
                        if(target.Driver!=null)
                        {
                            target.State=value;
                            Mark(target.Consumer,rank,false);
                            continue;
                        }
                        uint before=target.State;
                        target.Copy(output);
                        if(before==value) continue;
                        if(shortcuts && target.Through && rank<target.Consumer && target.Sent) ForwardThrough(target);
                        else Mark(target.Consumer,rank,false);
                    }
                }
                if(ready==0) break;
                rank=(activeChunk<<6)+Tree64.FirstBit(ready);
                if(rank>=end) break;
                ready&=ready-1;
            }
            TransitionSteps+=steps;
#if SIM_TEST || UNITY_EDITOR
            BoundSteps+=steps;
#endif
            BitSteps+=steps;
            return steps;
        }

        int RunFeedback(Op op)
        {
            int end=op.FeedbackEnd,steps=0;
            TransitionCalls++;
            while(true)
            {
                int rank=op.Rank;
                steps++;
                // The same single-bit evaluator as the ordinary path records
                // the actual sampled inputs for later LUT inspection/replay.
                StoreBit(op,(uint)(op.BitTable>>(int)BitIndex(op))&1u);
                var output=op.Write[0];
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
                if(following>=end) break;
                ready&=ready-1;
                op=code[following];
            }
            TransitionSteps+=steps;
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
