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
        internal static bool RecoverSnapshotBatches=Array.IndexOf(Environment.GetCommandLineArgs(),"-noBatchRecovery145")<0;
        internal MixedPlan Mixed;
        bool mixedPending;

        // Coalesce invalidations across a transaction and across paused edits.
        // SimpleDLS resolves structural edits on its order pass. Snapshot
        // skips that pass, so leave a request for the next eligible batch.
        void InvalidateMixed(bool configuration=false,bool layoutOnly=false)
        {
            if(snapshot && journal!=null) journal.detached=default;
            // A free port or a single-driver route cannot remove an earlier
            // refusal. In particular, keep pure Snapshot plans sparse even
            // when the edit clears the root's compiled template.
            if(layoutOnly && Mixed==null) return;
            Mixed=null;
            if(configuration || snapshot && RecoverSnapshotBatches) mixedPending=true;
        }

        // Snapshot reads device inputs behind one barrier. Reattaching a
        // unique driver to the very same stage in this transaction cannot
        // change its samples or PCG order. Keep both sparse edits, including
        // their queue marks. Any other invalidation cancels the proof.
        void EditSnapshotBatch(SimPin source,SimPin target,bool adding)
        {
            if(!RecoverSnapshotBatches || journal==null || ConflictCount!=0 ||
               !SnapshotAt(target.Consumer).Stage)
            {
                InvalidateMixed(layoutOnly:true);
                return;
            }
            var saved=journal.detached;
            if(adding && saved.plan!=null && saved.source==source && saved.target==target)
            {
                journal.detached=default;
                Mixed=saved.plan;
                mixedPending=false;
                return;
            }
            var previous=Mixed;
            InvalidateMixed(layoutOnly:true);
            if(!adding && previous!=null) journal.detached=(previous,source,target);
        }

        // Snapshot edits can leave holes in the original ranks, and new
        // stages live in the tail. Binding and resuming must see the same set.
        IEnumerable<Op> BatchOperations => tail==null ? ActiveCode : SnapshotOperations();

        // A sparse edit invalidates the packed layout. Pay for a new one
        // only when a caller actually requests another multi-tick batch.
        internal bool PrepareMixedBatch()
        {
            if(mixedPending) BindMixed();
            return Mixed!=null;
        }

#if SIM_TEST || UNITY_EDITOR
        internal int MixedBinds,OrderPasses,MixedAttempts;
        internal static bool ProfileBatches;
        internal long BindTime,RefreshTime,ResetTime;
        string batchRefusal;
        internal string BatchStatus => mixedPending ? "pending" : Mixed!=null ? "bound" : batchRefusal??"unbound";
#endif
        void BindMixed()
        {
#if SIM_TEST || UNITY_EDITOR
            MixedAttempts++;
            long start=ProfileBatches ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
            try { batchRefusal=BindMixedCore(); }
            finally { if(ProfileBatches) BindTime+=System.Diagnostics.Stopwatch.GetTimestamp()-start; }
#else
            BindMixedCore();
#endif
        }

        string BindMixedCore()
        {
            mixedPending=false;
            Mixed=null;
            if(!MixedEnabled) return "disabled";
            if(order!=null || OrderedExtension) return "ordered";
            if(root.IsBuiltin || root.SubChips.Length==0 || root.Template?.Pure==true) return "single or pure";
            bool nested=false;
            foreach(var op in BatchOperations)
            {
                if(op.Resolve!=null) continue;
                if(op.Boundary) { nested|=op.Chip!=root; continue; }
                if(!MixedPlan.Eligible(op.Chip)) return "unsupported operation";
            }
            // Conflicting routes across a hierarchical snapshot have multiple
            // resolution phases. Keep those in EventPlan.
            if(snapshot && nested && ConflictCount!=0) return "nested snapshot conflict";
            Mixed=new MixedPlan(root,snapshot);
#if SIM_TEST || UNITY_EDITOR
            MixedBinds++;
#endif
            return null;
        }

        internal int RunMixed(int limit,ref int stop,long started)
        {
            var result=Mixed.Run(limit,ref stop,started);
            Executed+=result.Executed;
            Links+=result.Links;
            // The sparse interpreter can resume on the very next single step.
#if SIM_TEST || UNITY_EDITOR
            long start=ProfileBatches ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
#endif
            calendar.Clear();
            tail?.Timers.Clear();
            Refresh();
#if SIM_TEST || UNITY_EDITOR
            long refreshed=ProfileBatches ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
#endif
            // Most batches return to a contiguous schedule. Avoid creating
            // an iterator at every handoff, including on short UI batches.
            if(tail==null)
            {
                for(int i=0;i<codeCount;i++) ResetDelivery(code[i]);
            }
            else foreach(var op in SnapshotOperations()) ResetDelivery(op);

            static void ResetDelivery(Op op)
            {
                op.Reusable=false;
                foreach(var p in op.Write) p.Sent=false;
            }
#if SIM_TEST || UNITY_EDITOR
            if(ProfileBatches)
            {
                RefreshTime+=refreshed-start;
                ResetTime+=System.Diagnostics.Stopwatch.GetTimestamp()-refreshed;
            }
#endif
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
        ulong mandatory,live;
        SimChip[] addedNodes=Array.Empty<SimChip>();
        SimPin[] addedPins=Array.Empty<SimPin>();
        int[] addedPositions=Array.Empty<int>();
        int appended;
        Dictionary<SimPin,(int index,int rank)> addedAddresses;
        Stack<int>[] vacant;
#if SIM_TEST || UNITY_EDITOR
        internal int AppendedRanks => appended;
        internal bool ContainsPort(SimPin pin) => Locate(pin,out _) || Array.IndexOf(pins,pin)>=0;
        internal int EditedSections;
#endif
        readonly bool snapshot;
        readonly MixedKernel kernel;
        readonly Dictionary<SimPin,(int index,int rank)> addresses;
        // Positive positions refer to the initial route array (one based),
        // negative positions to the overflow list. Only one driver per input.
        readonly int[] positions;
        int free,used;
#if SIM_TEST || UNITY_EDITOR
        internal int EditedWires;
        internal int AddedSlots => used;
#endif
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
            live=nodes.Length>=64 ? ~1UL : (1UL<<nodes.Length)-2;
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
                foreach(var p in chip.OutputPins) { map.Add(p,(list.Count,!snapshot && chip.IsBuiltin ? i : 0)); list.Add(p); }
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
            if(!snapshot && !edges.Any(e=>e.Conflict))
            {
                addresses=map;
                positions=new int[pins.Length];
                for(int i=0;i<edges.Length;i++) positions[edges[i].To]=i+1;
            }
        }

        ref Gate Operation(int rank)
        {
            if(rank<gates.Length) return ref gates[rank];
            return ref kernel.Tail[rank-gates.Length];
        }

        ref int Position(int index)
        {
            if(index<positions.Length) return ref positions[index];
            return ref addedPositions[index-positions.Length];
        }

        bool Locate(SimPin pin,out (int index,int rank) address) =>
            addresses.TryGetValue(pin,out address) ||
            addedAddresses!=null && addedAddresses.TryGetValue(pin,out address);

        // Free root ports have no routes and need no kernel storage. Retire
        // an original slot by identity. A later wire to a new generation
        // will miss Locate and request a fresh layout before the next batch.
        internal bool ForgetPort(SimPin pin)
        {
            if(addresses==null) return false;
            if(!addresses.TryGetValue(pin,out var address)) return true;
            if(address.rank!=0 || positions[address.index]!=0) return false;
            addresses.Remove(pin);
            pins[address.index]=null;
            slots[address.index]=default;
            return true;
        }

        // A disconnected independent leaf can keep its own mixed execution
        // rank even when the interpreter moves another leaf into the gap.
        // Recycle only matching opcodes so pin spans and timer storage agree.
        internal bool TrySection(SimChip child,bool adding)
        {
            if(addresses==null || !Eligible(child)) return false;
            var kind=Opcode(child);
            if(kind is not (Kind.Nand or Kind.Tri or Kind.Clock or Kind.Pulse)) return false;
            int rank;
            bool timed=kind is Kind.Clock or Kind.Pulse;
            var holes=vacant?[(int)kind];
            if(!adding)
            {
                if(!Locate(child.OutputPins[0],out var output)) return false;
                rank=output.rank;
                ref var old=ref Operation(rank);
                if(old.Op!=kind || old.Start!=old.End || old.Extra!=0) return false;
                foreach(var pin in child.InputPins)
                    if(!Locate(pin,out var input) || Position(input.index)!=0) return false;
                vacant??=new Stack<int>[(int)Kind.Vacant];
                (vacant[(int)kind]??=new Stack<int>()).Push(rank);
            }
            else if(holes!=null && holes.Count>0) rank=holes.Pop();
            else
            {
                rank=kernel.Append(timed);
                if(addedNodes.Length!=kernel.Tail.Length)
                {
                    Array.Resize(ref addedNodes,kernel.Tail.Length);
                    Array.Resize(ref addedPins,kernel.TailSlots.Length);
                    Array.Resize(ref addedPositions,kernel.TailSlots.Length);
                }
                int offset=3*appended++;
                kernel.Tail[rank-nodes.Length]=new Gate { Input=pins.Length+offset, Memory=offset };
            }

            bool original=rank<nodes.Length;
            var index=original ? addresses : (addedAddresses??=new Dictionary<SimPin,(int,int)>());
            var storage=original ? pins : addedPins;
            ref var gate=ref Operation(rank);
            int first=gate.Input;
            gate=new Gate { Op=adding ? kind : Kind.Vacant, Input=first, Output=first+child.InputPins.Length,
                Memory=gate.Memory, Mandatory=(byte)(timed ? 1 : 0) };
            if(original) nodes[rank]=adding ? child : null;
            else addedNodes[rank-nodes.Length]=adding ? child : null;
            for(int i=first;i<=gate.Output;i++)
            {
                var pin=i==gate.Output ? child.OutputPins[0] : child.InputPins[i-first];
                if(adding) index.Add(pin,(i,rank));
                else index.Remove(pin);
                storage[original ? i : i-pins.Length]=adding ? pin : null;
            }
            if(rank<64)
            {
                ulong bit=1UL<<rank;
                if(adding) live|=bit; else live&=~bit;
                if(adding && timed) mandatory|=bit; else mandatory&=~bit;
            }
#if SIM_TEST || UNITY_EDITOR
            EditedSections++;
#endif
            return true;
        }

        // A verified single-driver topological edit leaves every gate and
        // slot intact. The mixed kernel can use a different topological order
        // from the interpreter, so independently check the two endpoint ranks.
        internal bool TryWire(SimPin source,SimPin target,bool adding)
        {
            if(addresses==null || !Locate(source,out var from) ||
               !Locate(target,out var to) ||
               to.rank!=0 && from.rank>=to.rank || (from.rank<nodes.Length ? nodes[from.rank] : addedNodes[from.rank-nodes.Length])!=source.parentChip) return false;
            ref var gate=ref Operation(from.rank);
            ref int position=ref Position(to.index);
            if(adding)
            {
                if(position!=0 || target.numInputConnections!=1) return false;
                int slot=free;
                if(slot==0)
                {
                    slot=checked(++used);
                    if(slot>=kernel.Added.Length)
                        Array.Resize(ref kernel.Added,checked(Math.Max(8,kernel.Added.Length*2)));
                }
                else free=kernel.Added[slot].Next;
                kernel.Added[slot]=new AddedEdge {
                    Link=new Edge { From=from.index,To=to.index,Rank=to.rank },Next=gate.Extra };
                if(gate.Extra!=0) kernel.Added[gate.Extra].Previous=slot;
                gate.Extra=slot;
                position=-slot;
            }
            else
            {
                if(position==0 || target.numInputConnections!=0) return false;
                if(position>0)
                {
                    int index=position-1;
                    if(index<gate.Start || index>=gate.End || edges[index].From!=from.index) return false;
                    int last=--gate.End;
                    if(index!=last)
                    {
                        edges[index]=edges[last];
                        positions[edges[index].To]=index+1;
                    }
                }
                else
                {
                    int slot=-position;
                    ref var edge=ref kernel.Added[slot];
                    if(edge.Link.From!=from.index) return false;
                    if(edge.Previous!=0) kernel.Added[edge.Previous].Next=edge.Next;
                    else gate.Extra=edge.Next;
                    if(edge.Next!=0) kernel.Added[edge.Next].Previous=edge.Previous;
                    edge.Next=free;
                    free=slot;
                }
                position=0;
            }
#if SIM_TEST || UNITY_EDITOR
            EditedWires++;
#endif
            return true;
        }

        static void ReadSlot(SimPin p,ref Slot slot)
        {
            if(p==null) return;
            slot=new Slot { Id=p.ID, Owner=p.parentChip.ID, Value=p.State,
                Author=p.latestSourceID, Parent=p.latestSourceParentChipID,
                Received=p.numInputsReceivedThisFrame, Stamp=p.lastUpdatedFrameIndex };
        }
        static void PublishSlot(SimPin p,ref Slot s)
        {
            if(p==null) return;
            p.State=s.Value;
            p.latestSourceID=s.Author;
            p.latestSourceParentChipID=s.Parent;
            p.lastUpdatedFrameIndex=s.Stamp;
            p.numInputsReceivedThisFrame=s.Received;
        }

        internal Cursor Run(int limit,ref int stop,long started)
        {
            for(int i=0;i<slots.Length;i++) ReadSlot(pins[i],ref slots[i]);
            for(int i=1;i<nodes.Length;i++)
            {
                ref var g=ref gates[i];
                if(g.Op==Kind.Key) g.Key=SimKeyboardHelper.Bit((char)nodes[i].InternalState[0]);
                if(g.Op is not (Kind.Ram or Kind.Pulse)) continue;
                Array.Copy(nodes[i].InternalState,0,memory,g.Memory,g.Op==Kind.Ram?257:3);
                g.Due=nodes[i].PulseDue;
            }
            for(int i=0;i<3*appended;i++) ReadSlot(addedPins[i],ref kernel.TailSlots[i]);
            for(int i=0;i<appended;i++)
            {
                ref var gate=ref kernel.Tail[i];
                if(gate.Op!=Kind.Pulse) continue;
                Array.Copy(addedNodes[i].InternalState,0,kernel.TailMemory,gate.Memory,3);
                gate.Due=addedNodes[i].PulseDue;
            }
            var rng=Simulator.rng;
            var state=new Cursor { Count=nodes.Length+appended,Routes=edges.Length,Limit=limit,
                Tick=Simulator.simulationFrame,Period=Simulator.stepsPerClockTransition,Keys=SimKeyboardHelper.Keys,
                Always=mandatory,Next=nodes.Length+appended>64 ? 0 : live,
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
                for(int j=gate.Input;j<gate.Output;j++) PublishSlot(pins[j],ref slots[j]);
                Callbacks++;
                Simulator.InvokeExtension(node.Template.Extension,node,state.Tick);
                for(int j=0;j<node.OutputPins.Length;j++) ReadSlot(pins[gate.Output+j],ref slots[gate.Output+j]);
                // Resume even after a slow callback. Commit the whole current
                // tick (including later callbacks) before yielding to the UI.
                if(Simulator.BatchTimeExpired(started)) state.Limit=state.Done+1;
            } while(true);
            for(int i=0;i<slots.Length;i++) PublishSlot(pins[i],ref slots[i]);
            for(int i=1;i<nodes.Length;i++)
            {
                ref var g=ref gates[i];
                if(g.Op is not (Kind.Ram or Kind.Pulse)) continue;
                Array.Copy(memory,g.Memory,nodes[i].InternalState,0,g.Op==Kind.Ram?257:3);
                if(g.Op==Kind.Pulse) nodes[i].PulseDue=g.Due;
                else nodes[i].LastReadAddress=g.LastRead;
            }
            for(int i=0;i<3*appended;i++) PublishSlot(addedPins[i],ref kernel.TailSlots[i]);
            for(int i=0;i<appended;i++)
            {
                ref var gate=ref kernel.Tail[i];
                if(gate.Op!=Kind.Pulse) continue;
                Array.Copy(kernel.TailMemory,gate.Memory,addedNodes[i].InternalState,0,3);
                addedNodes[i].PulseDue=gate.Due;
            }
            return state;
        }
    }
}
