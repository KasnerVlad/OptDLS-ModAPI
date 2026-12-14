using System;
using System.Collections.Generic;
using System.Linq;
using DLS.Description;
using DLS.Kernel;
using static DLS.Kernel.MixedKernel;

namespace DLS.Simulation
{
    internal sealed partial class EventPlan
    {
        internal static bool MixedEnabled=true;
        internal MixedPlan Mixed;
        void BindMixed()
        {
            Mixed=null;
            if(!MixedEnabled || order!=null || OrderedExtension || root.IsBuiltin ||
               root.SubChips.Length is 0 or >63 || root.Template?.Pure==true) return;
            foreach(var child in root.SubChips)
                if(!MixedPlan.Eligible(child)) return;
            Mixed=new MixedPlan(root,snapshot);
        }

        internal int RunMixed(int limit,ref int stop,long started)
        {
            var result=Mixed.Run(limit,ref stop,started);
            Executed+=result.Executed;
            Links+=result.Links;
            // The sparse interpreter can resume on the very next single step.
            calendar.Clear();
            current.MarkAll();
            foreach(var op in code)
            {
                op.Reusable=false;
                foreach(var p in op.Write) p.Sent=false;
            }
            return result.Done;
        }
    }

    // Binding is specific to the execution order chosen on the initial tick.
    // The compact path handles one frontier word with no hierarchical routes.
    internal sealed class MixedPlan
    {
        readonly SimChip[] nodes;
        readonly SimPin[] pins;
        readonly Gate[] gates;
        readonly Slot[] slots;
        readonly uint[] memory;
        readonly Edge[] edges;
        readonly ulong mandatory;
        readonly bool snapshot;
        readonly MixedKernel kernel;
        internal int Calls,Callbacks;
        internal bool BurstExecuted=>kernel.BurstExecuted;
        bool faulted;

        static Kind Opcode(SimChip c) => c.ChipType switch
        {
            ChipType.Nand=>Kind.Nand, ChipType.TriStateBuffer=>Kind.Tri,
            ChipType.Pulse=>Kind.Pulse, ChipType.Clock=>Kind.Clock,
            ChipType.Key=>Kind.Key, ChipType.dev_Ram_8Bit=>Kind.Ram,
            _=>Kind.Callback
        };
        internal static bool Eligible(SimChip c)
        {
            if(!c.IsBuiltin) return false;
            var kind=Opcode(c);
            if(kind==Kind.Callback) return c.Template?.Extension is { } e && e.Known(c) &&
                (e.Effects & (LogicEffects.Random|LogicEffects.Delay))==0;
            int inputs=kind==Kind.Ram?5:kind==Kind.Pulse?1:kind is Kind.Clock or Kind.Key?0:2;
            int words=kind==Kind.Ram?257:kind==Kind.Pulse?3:kind==Kind.Key?1:0;
            return c.OutputPins.Length==1 && c.InputPins.Length==inputs && c.InternalState.Length>=words;
        }

        internal MixedPlan(SimChip root,bool snapshot)
        {
            this.snapshot=snapshot;
            nodes=new SimChip[root.SubChips.Length+1];
            gates=new Gate[nodes.Length];
            nodes[0]=root;
            var map=new Dictionary<SimPin,(int index,int rank)>();
            var list=new List<SimPin>();
            int words=0;
            for(int i=0;i<nodes.Length;i++)
            {
                if(i!=0) nodes[i]=root.SubChips[snapshot?i-1:nodes.Length-1-i];
                var chip=nodes[i];
                ref var g=ref gates[i];
                g.Op=i==0?Kind.Inputs:Opcode(chip);
                g.Input=list.Count;
                foreach(var p in chip.InputPins) { map.Add(p,(list.Count,i)); list.Add(p); }
                g.Output=list.Count;
                foreach(var p in chip.OutputPins) { map.Add(p,(list.Count,0)); list.Add(p); }
                g.Memory=words;
                words+=g.Op==Kind.Ram?257:g.Op==Kind.Pulse?3:0;
                if(g.Op is Kind.Clock or Kind.Pulse or Kind.Callback) mandatory|=1UL<<i;
            }
            pins=list.ToArray();
            slots=new Slot[pins.Length];
            memory=new uint[Math.Max(1,words)];
            var routes=new List<Edge>();
            var conflicts=snapshot?new List<Edge>():null;
            for(int i=0;i<nodes.Length;i++)
            {
                gates[i].Start=routes.Count;
                foreach(var p in i==0?root.InputPins:nodes[i].OutputPins)
                foreach(var target in p.ConnectedTargetPins)
                {
                    var dest=map[target];
                    bool conflict=target.numInputConnections>1;
                    if(conflict && i>0 && !snapshot) mandatory|=1UL<<i;
                    var group=snapshot && conflict?conflicts:routes;
                    group.Add(new Edge { From=map[p].index,To=dest.index,Rank=dest.rank,Conflict=conflict });
                }
                gates[i].End=routes.Count;
            }
            // Each producer owns a range of single-driver routes. Snapshot
            // conflicts follow in stable target order for identical PCG offsets.
            if(snapshot) routes.AddRange(conflicts.OrderBy(e=>e.To));
            edges=routes.ToArray();
            kernel=new MixedKernel(gates,edges,slots,memory);
        }

        void ReadSlot(int i)
        {
            var p=pins[i];
            slots[i]=new Slot { Id=p.ID, Owner=p.parentChip.ID, Value=p.State,
                Author=p.latestSourceID, Parent=p.latestSourceParentChipID,
                Received=p.numInputsReceivedThisFrame, Stamp=p.lastUpdatedFrameIndex };
        }
        void PublishSlot(int i)
        {
            var p=pins[i];
            ref var s=ref slots[i];
            p.State=s.Value;
            p.latestSourceID=s.Author;
            p.latestSourceParentChipID=s.Parent;
            p.lastUpdatedFrameIndex=s.Stamp;
            p.numInputsReceivedThisFrame=s.Received;
        }

        internal Cursor Run(int limit,ref int stop,long started)
        {
            if(faulted) throw new InvalidOperationException("Reset the failed logic callback before resuming");
            for(int i=0;i<slots.Length;i++) ReadSlot(i);
            for(int i=1;i<nodes.Length;i++)
            {
                ref var g=ref gates[i];
                if(g.Op==Kind.Key) g.Key=SimKeyboardHelper.Bit((char)nodes[i].InternalState[0]);
                if(g.Op is not (Kind.Ram or Kind.Pulse)) continue;
                Array.Copy(nodes[i].InternalState,0,memory,g.Memory,g.Op==Kind.Ram?257:3);
                g.Due=nodes[i].PulseDue;
            }
            var rng=Simulator.rng;
            var state=new Cursor { Count=nodes.Length,Routes=edges.Length,Limit=limit,
                Tick=Simulator.simulationFrame,Period=Simulator.stepsPerClockTransition,Keys=SimKeyboardHelper.Keys,
                Always=mandatory,Next=(ulong.MaxValue>>(64-nodes.Length))&~1UL,
                I=rng.i,J=rng.j,Snapshot=snapshot?1:0 };
            long draws=rng.draws;
            do
            {
                kernel.Run(Simulator.Burst,ref state,rng.table,ref stop);
                Calls++;
                rng.i=state.I;
                rng.j=state.J;
                rng.draws=draws+state.Done+(state.Callback==0?0:1);
                Simulator.Pcg=state.Pcg;
                Simulator.InitialPcg=state.Initial;
                Simulator.simulationFrame=state.Tick;
                Simulator.canDynamicReorderThisFrame=(state.Tick-1)%100==0;
                if(state.Callback==0) break;
                int rank=state.Callback;
                var node=nodes[rank];
                var gate=gates[rank];
                for(int j=gate.Input;j<gate.Output;j++) PublishSlot(j);
                Callbacks++;
                try { node.Template.Extension.Execute(node,state.Tick); }
                catch { faulted=true; throw; }
                for(int j=0;j<node.OutputPins.Length;j++) ReadSlot(gate.Output+j);
                // Resume even after a slow callback. Commit the whole current
                // tick (including later callbacks) before yielding to the UI.
                if(Simulator.BatchTimeExpired(started)) state.Limit=state.Done+1;
            } while(true);
            for(int i=0;i<slots.Length;i++) PublishSlot(i);
            for(int i=1;i<nodes.Length;i++)
            {
                ref var g=ref gates[i];
                if(g.Op is not (Kind.Ram or Kind.Pulse)) continue;
                Array.Copy(memory,g.Memory,nodes[i].InternalState,0,g.Op==Kind.Ram?257:3);
                if(g.Op==Kind.Pulse) nodes[i].PulseDue=g.Due;
                else nodes[i].LastReadAddress=g.LastRead;
            }
            return state;
        }
    }
}
