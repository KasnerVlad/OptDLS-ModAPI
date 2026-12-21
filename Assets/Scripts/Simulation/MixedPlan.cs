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
        bool mixedPending;

        // A sparse edit invalidates the packed layout. Pay for a new one
        // only when a caller actually requests another multi-tick batch.
        internal bool PrepareMixedBatch()
        {
            if(mixedPending) BindMixed();
            return Mixed!=null;
        }

        void BindMixed()
        {
            mixedPending=false;
            Mixed=null;
            if(!MixedEnabled || order!=null || OrderedExtension || root.IsBuiltin ||
               root.SubChips.Length ==0 || root.Template?.Pure==true) return;
            bool nested=false;
            foreach(var op in ActiveCode)
            {
                if(op.Resolve!=null) continue;
                if(op.Boundary) { nested|=op.Chip!=root; continue; }
                if(!MixedPlan.Eligible(op.Chip)) return;
            }
            // Conflicting routes across a hierarchical snapshot have multiple
            // resolution phases. Keep those in EventPlan.
            if(snapshot && nested && ConflictCount!=0) return;
            Mixed=new MixedPlan(root,snapshot);
        }

        internal int RunMixed(int limit,ref int stop,long started)
        {
            var result=Mixed.Run(limit,ref stop,started);
            Executed+=result.Executed;
            Links+=result.Links;
            // The sparse interpreter can resume on the very next single step.
            calendar.Clear();
            Refresh();
            foreach(var op in ActiveCode)
            {
                op.Reusable=false;
                foreach(var p in op.Write) p.Sent=false;
            }
            return result.Done;
        }
    }

    // Binding is specific to the execution order chosen on the initial tick.
    // Entry and exit operations preserve the ordered custom-chip pin transfers.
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
            var sequence=new List<(SimChip chip,bool exit)>{(root,false)};
            void Emit(SimChip parent)
            {
                for(int j=0;j<parent.SubChips.Length;j++)
                {
                    var child=parent.SubChips[snapshot?j:parent.SubChips.Length-1-j];
                    sequence.Add((child,false));
                    if(child.IsBuiltin) continue;
                    Emit(child);
                    if(!snapshot) sequence.Add((child,true));
                }
            }
            Emit(root);
            nodes=sequence.Select(o=>o.chip).ToArray();
            gates=new Gate[nodes.Length];
            var map=new Dictionary<SimPin,(int index,int rank)>();
            var list=new List<SimPin>();
            int words=0;
            for(int i=0;i<nodes.Length;i++)
            {
                var chip=nodes[i];
                ref var g=ref gates[i];
                g.Op=i==0 || !chip.IsBuiltin ? Kind.Inputs:Opcode(chip);
                if(sequence[i].exit)
                {
                    foreach(var p in chip.OutputPins) map[p]=(map[p].index,i);
                    continue;
                }
                int rank=snapshot && !chip.IsBuiltin ? 0 : i;
                g.Input=list.Count;
                foreach(var p in chip.InputPins) { map.Add(p,(list.Count,rank)); list.Add(p); }
                g.Output=list.Count;
                foreach(var p in chip.OutputPins) { map.Add(p,(list.Count,0)); list.Add(p); }
                g.Memory=words;
                words+=g.Op==Kind.Ram?257:g.Op==Kind.Pulse?3:0;
            }
            pins=list.ToArray();
            slots=new Slot[pins.Length];
            memory=new uint[Math.Max(1,words)];
            var routes=new List<Edge>();
            var conflicts=snapshot?new List<Edge>():null;
            void Route(int i,SimPin p)
            {
                foreach(var target in p.ConnectedTargetPins)
                {
                    var dest=map[target];
                    bool conflict=target.numInputConnections>1;
                    if(conflict && i>0 && !snapshot) gates[i].Mandatory=1;
                    var group=snapshot && conflict?conflicts:routes;
                    group.Add(new Edge { From=map[p].index,To=dest.index,Rank=dest.rank,Conflict=conflict });
                    if(snapshot && dest.rank==0 && target.parentChip!=root)
                        Route(i,target);
                }
            }
            for(int i=0;i<nodes.Length;i++)
            {
                gates[i].Start=routes.Count;
                if(gates[i].Op is Kind.Clock or Kind.Pulse or Kind.Callback) gates[i].Mandatory=1;
                if(!snapshot || i==0 || nodes[i].IsBuiltin)
                {
                    bool entry=i==0 || !nodes[i].IsBuiltin && !sequence[i].exit;
                    foreach(var p in entry ? nodes[i].InputPins : nodes[i].OutputPins) Route(i,p);
                }
                if(i<64 && gates[i].Mandatory!=0) mandatory|=1UL<<i;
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
                Always=mandatory,Next=nodes.Length>64?0:(ulong.MaxValue>>(64-nodes.Length))&~1UL,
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
                Simulator.InvokeExtension(node.Template.Extension,node,state.Tick);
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
