using System;
using System.Collections.Generic;
using DLS.Description;

namespace DLS.Simulation
{
    internal sealed partial class EventPlan
    {
        LocalOrder order;
        int[] timerRanks;

        void SetRank(Op op,int rank)
        {
            if(op.Rank==rank) return;
            op.Rank=rank;
            if(timerRanks==null) op.TimerId=rank;
            else timerRanks[op.TimerId]=rank;
            if(op.Resolve!=null) op.Resolve.Resolver=rank;
            else foreach(var p in op.Read) p.Consumer=rank;
        }

        // A connected input becomes ready on its last delivery. In a fixed
        // order that delivery is either before the child (this pass) or after
        // it (still counted from the previous pass). Only a direct self-wire
        // can deliver DURING the child's output propagation, just before reset.
        // Other scopes cannot initiate a swap, even in a multi-chip cycle.
        sealed class LocalOrder
        {
            readonly EventPlan plan;
            readonly Dictionary<SimChip,(bool active,int draws)> scopes=new();
            readonly Dictionary<SimPin,int> arrivals=new();
            uint preview;
            int count;

            internal LocalOrder(EventPlan plan)
            {
                this.plan=plan;
                Collect(plan.root);
            }

            int Conflicts(SimPin[] pins)
            {
                int draws=0;
                foreach(var p in pins)
                    if(p.numInputConnections>1)
                    {
                        arrivals[p]=0;
                        draws+=p.numInputConnections-1;
                    }
                return draws;
            }

            (bool active,int draws) Collect(SimChip c)
            {
                if(c.IsBuiltin || c.Template?.Pure==true) return default;
                bool active=false;
                int draws=Conflicts(c.OutputPins);
                foreach(var child in c.SubChips)
                {
                    var nested=Collect(child);
                    active|=nested.active;
                    draws+=nested.draws+Conflicts(child.InputPins);
                    foreach(var p in child.OutputPins)
                        foreach(var dest in p.ConnectedTargetPins)
                            if(dest.isInput && dest.parentChip==child) active=true;
                }
                if(active || draws!=0) scopes[c]=(active,draws);
                return (active,draws);
            }

            // The snapshot commit buffer is unused by SimpleDLS. Hold only
            // pending operations there while ranks move, preserving next-tick work.
            void Hold(Op op)
            {
                if(op.Pending) return;
                op.Pending=true;
                plan.buffer[count++]=op;
            }

            internal void Update()
            {
                preview=Simulator.Pcg;
                arrivals.Clear();
                var tree=plan.current;
                while(!tree.Empty) Hold(plan.code[tree.Take(tree.FirstChunk())]);
                Visit(plan.root);
                while(count!=0)
                {
                    var op=plan.buffer[--count];
                    op.Pending=false;
                    tree.Mark(op.Rank);
                }
            }

            // Preview just the PCG positions and ready counters. Drain consumes
            // the actual draws between conflicts in precisely the original order.
            void Send(SimPin[] pins)
            {
                foreach(var pin in pins)
                    foreach(var dest in pin.ConnectedTargetPins)
                    {
                        if(dest.numInputConnections>1)
                        {
                            arrivals.TryGetValue(dest,out int n);
                            if(n!=0) Simulator.RandomBool(ref preview);
                            arrivals[dest]=++n;
                            if(n!=dest.numInputConnections) continue;
                        }
                        if(dest.isInput) dest.parentChip.numInputsReady++;
                    }
            }

            void Visit(SimChip c)
            {
                if(!scopes.TryGetValue(c,out var scope)) return;
                if(!scope.active)
                {
                    for(int n=0;n<scope.draws;n++) Simulator.RandomBool(ref preview);
                    return;
                }
                Send(c.InputPins);
                var children=c.SubChips;
                int first=-1,start=0;
                for(int i=children.Length-1;i>=0;i--)
                {
                    bool draw=i>0 && !children[i].Sim_IsReady();
                    bool swap=draw && Simulator.RandomBool(ref preview) &&
                        !ChipTypeHelper.IsBusOriginType(children[i-1].ChipType);
                    if(swap)
                    {
                        if(first<0)
                        {
                            first=i;
                            start=children[i].Entry;
                        }
                        (children[i-1],children[i])=(children[i],children[i-1]);
                    }
                    var chosen=children[i];
                    if(draw)
                    {
                        var op=plan.code[chosen.Entry];
                        op.DrawBefore=true;
                        Hold(op);
                    }
                    Visit(chosen);
                    Send(chosen.OutputPins);
                    chosen.numInputsReady=0;
                    if(!swap && first>=0)
                    {
                        // Reindex only the contiguous run of adjacent swaps.
                        plan.position=start;
                        for(int j=first;j>=i;j--) plan.Reindex(children[j]);
                        for(int rank=start;rank<plan.position;rank++)
                        {
                            var op=plan.code[rank]=plan.spare[rank];
                            plan.spare[rank]=null;
                            plan.SetRank(op,rank);
                        }
                        first=-1;
                    }
                }
            }
        }
    }
}
