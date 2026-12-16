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
        bool shortcuts;

        // A transparent port owns exactly one write and exactly one read.
        // Preserve its ABI value and immediate source even when the scheduler
        // skips the corresponding boundary. Rank checks forbid crossing ticks.
        void CompileTransfers()
        {
            bool safe=!snapshot && noCallbacks && order==null;
            shortcuts=safe && ShortRoutes;
            int end=0;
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
                        if(!shortcuts || op.Chip==root || port.numInputConnections!=1 ||
                           port.ConnectedTargetPins.Length!=1) continue;
                        var nextPin=port.ConnectedTargetPins[0];
                        port.Through=nextPin.numInputConnections==1 && nextPin.Consumer>i &&
                            nextPin.Width==port.Width && !port.DrivesConflict;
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
                if(op.BitTable<0 || !LaneGroups || op.Write[0].DrivesConflict) continue;

                // Group only consecutive, independent output producers. All
                // writes leave the group, and cannot trigger a hidden route
                // back into it. Keep the original rank for every delivery.
                if(i+1>=code.Length || code[i+1].GroupEnd==0 ||
                   code[i+1].BitTable!=op.BitTable || code[i+1].Read.Length!=op.Read.Length ||
                   (i>>6)!=((i+1)>>6)) end=i+1;
                bool terminal=true;
                foreach(var target in op.Write[0].ConnectedTargetPins)
                    if(target.parentChip!=root || target.isInput || target.numInputConnections!=1)
                    { terminal=false; break; }
                if(terminal) op.GroupEnd=end;
            }
        }

        void ForwardThrough(SimPin port)
        {
            while(true)
            {
                port.SentValue=port.State;
                var target=port.ConnectedTargetPins[0];
                uint prior=target.State;
                target.Copy(port);
                Bypassed++;
                Links++;
                if(prior==target.State) return;
                if(!target.Through || !target.Sent)
                {
                    Mark(target.Consumer,port.Consumer,false);
                    return;
                }
                port=target;
            }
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
