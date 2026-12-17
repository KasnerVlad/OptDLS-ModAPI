using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using DLS.Description;
using DLS.Kernel;

namespace DLS.Simulation
{
    // Each operation owns its writes. Wires are linked once, including the entry
    // and exit points where SimpleDLS may observe a late value.
    internal sealed partial class EventPlan : IDisposable
    {
        sealed class Op
        {
            internal SimChip Chip;
            internal SimPin[] Read, Write;
            internal bool Stage, Boundary, DrawBefore, Pending;
            internal int Rank, TimerId, Degree, Level, GraphId;
            internal int BitTable=-1,GroupEnd,FeedbackEnd;
            internal Region Region;
            internal LogicBlock Native;
            internal SimPin Resolve;
            internal bool[] Choices;
            internal int ActiveResolver;
            internal PcgAdvance ChoicePrefix;
            internal bool DeliveryOnly,Reusable,RequiresTick;
            internal uint[] Previous;
            internal List<Bus> Closing;

        }

        readonly SimChip root;
        readonly bool snapshot;
        int snapshotOrdinal;
        Op[] code, spare;
        Op[] recurrent;
        Op[] clocks, keys, pulses;
        Op[] buffer;
        Calendar calendar;
        ulong lastKeys;
        Region[] regions;
        readonly List<LogicBlock> native=new();
        readonly Dictionary<SimChip,LogicBlock.VisibleLevel> visible=new();
        uint[] external;
        readonly Op single;
        readonly List<Op> conflicts = new();
        int commitCount, period = -1;
        Tree64 current,next;
        internal static bool LocalLeaves=Array.IndexOf(Environment.GetCommandLineArgs(),"-treePerRank")<0;
        int activeChunk=-1;
        ulong ready;

        public long Executed, Partial, Full, Links;
        public int Count => code.Length;
        internal bool OrderedExtension { get; private set; }
        internal string LayoutStats => $"{native.Count},{native.Sum(b=>b.VectorLanes)},{native.Sum(b=>b.DirectReads)},{native.Sum(b=>b.SharedReads)}";
        public bool Packed => native.Any(block=>block.Packed);
        public EventPlan(SimChip root, bool snapshot,Action checkpoint=null,bool section=false)
        {
            this.root=root;
            this.snapshot=snapshot;
            var ops=new List<Op>();
            var pins=snapshot ? new List<SimPin>() : null;
            var inputs=snapshot ? new Dictionary<SimPin,List<SimPin>>() : null;
            var blocks=new List<Region>();
            void Add(SimChip c, SimPin[] read,SimPin[] write,bool stage=false,bool boundary=false,Region region=null)
            {
                var op=new Op { Chip=c,Read=read,Write=write,Stage=stage,Boundary=boundary,Region=region };
                if(!boundary) c.Entry=ops.Count;
                foreach(var p in read) p.Consumer=ops.Count;
                foreach(var p in write) p.Sent=false;
                ops.Add(op);
            }
            void Send(SimPin p)
            {
                foreach(var target in p.ConnectedTargetPins)
                {
                    if(target.numInputConnections<=1) continue;
                    if(!inputs.TryGetValue(target,out var list)) inputs[target]=list=new List<SimPin>();
                    list.Add(p);
                }
            }
            int emitted=0;
            void Emit(SimChip c)
            {
                if((emitted++&1023)==0) checkpoint?.Invoke();
                // Only Snapshot builds the ordered resolver list. SimpleDLS
                // records conflicts directly on the scheduled producers below.
                if(snapshot)
                {
                    c.SnapshotOrdinal=snapshotOrdinal++;
                    pins.AddRange(c.InputPins);
                    pins.AddRange(c.OutputPins);
                    if(c!=root) foreach(var p in c.OutputPins) Send(p);
                }
                if(c.ImageView && (snapshot || !DefinitionCompiler.CanExecuteImage(c.Template)))
                    DefinitionCompiler.Materialize(c);
                if(c.Closed && (snapshot || !Simulator.UseTables)) DefinitionCompiler.Expand(c);
                var table=c.Template?.Table;
                bool use=table!=null && (snapshot ? table.directOp!=null || Simulator.UseTables && table.delayTicks>1 : Simulator.UseTables);
                if(use)
                {
                    var r=c.Region;
                    if(r==null || r.Snapshot!=snapshot) r=c.Region=new Region(c,snapshot);
                    blocks.Add(r);
                    Add(c,c.InputPins,c.OutputPins,true,false,r);
                    return;
                }
                // A former LUT may now be a routed hierarchy. Its previous
                // sample must not overwrite live pins when the UI inspects it.
                c.Region=null;
                if(!snapshot && Simulator.Native && !c.IsBuiltin && c.Template?.Pure==true && !c.Template.Route &&
                    c.InputPins.Length>0 && ((c==root && !section) || c.Template.Table==null && c.Template.Children.Length>=8))
                {
                    Add(c,c.InputPins,c.OutputPins,true);
                    var logic=new LogicBlock(c);
                    native.Add(logic);
                    ops[ops.Count-1].Native=logic;
                    return;
                }
                if(c.IsBuiltin)
                {
                    Add(c,c.InputPins,c.OutputPins,!DefinitionCompiler.IsRoute(c.ChipType));
                    return;
                }
                if(snapshot) foreach(var p in c.InputPins) Send(p);
                c.Entry=ops.Count;
                Add(c,c.InputPins,c.InputPins,false,true);
                for(int i=0;i<c.SubChips.Length;i++) Emit(c.SubChips[snapshot ? i : c.SubChips.Length-i-1]);
                c.Exit=ops.Count;
                Add(c,c.OutputPins,c.OutputPins,false,true);
            }
            try { Emit(root); }
            catch { Dispose(); throw; }
            regions=blocks.ToArray();
            bool selfFeed=false;
            foreach(var op in ops)
                foreach(var p in op.Write)
                {
                    p.DrivesConflict=false;
                    if(snapshot) continue;
                    foreach(var target in p.ConnectedTargetPins)
                    {
                        if(target.numInputConnections>1) p.DrivesConflict=true;
                        if(!p.isInput && target.isInput && p.parentChip==target.parentChip) selfFeed=true;
                    }
                }
            if(snapshot)
            {
                foreach(var pin in pins)
                {
                    if(!inputs.TryGetValue(pin,out var sources)) continue;
                    var resolve=new Op { Resolve=pin,Read=sources.ToArray(),Write=new[]{pin},Choices=new bool[sources.Count-1],Previous=new uint[sources.Count] };
                    conflicts.Add(resolve);
                    pin.Resolver=ops.Count;
                    ops.Add(resolve);
                }
                SortRoutes(ops);
            }
            code=ops.ToArray();
            if(!snapshot) spare=new Op[code.Length];
            if(selfFeed)
            {
                timerRanks=new int[code.Length];
                order=new LocalOrder(this);
            }
            for(int i=0;i<code.Length;i++)
            {
                Op op=code[i];
                op.TimerId=op.Rank=i;
                if(snapshot && op.Resolve==null) IndexSnapshotWriter(op);
                var extension=op.Chip?.Template?.Extension;
                op.RequiresTick=op.Chip?.ChipType==ChipType.Buzzer || extension?.NeedsTick(op.Chip)==true;
                if(extension?.Ordered(op.Chip)==true) OrderedExtension=true;
                if(timerRanks!=null) timerRanks[i]=i;
                if(op.Resolve!=null) op.Resolve.Resolver=i;
                else foreach(var p in op.Read) p.Consumer=i;
            }
            // A detached child is compiled at its eventual depth. Its parent
            // owns the execution queues and takes over its native resources.
            if(section) return;
            try
            {
                if(!snapshot && Simulator.ShareSignals) LinkSignals(checkpoint);
            }
            catch { Dispose(); throw; }
            recurrent=code.Where(o=>o.RequiresTick || o.Write.Any(p=>p.DrivesConflict)).ToArray();
            keys=code.Where(o=>o.Chip?.ChipType==ChipType.Key).ToArray();
            pulses=code.Where(o=>o.Chip?.ChipType==ChipType.Pulse).ToArray();
            clocks=code.Where(o=>o.Chip?.ChipType==ChipType.Clock).ToArray();
            buffer=new Op[code.Length];
            external=new uint[root.InputPins.Length];
            if(code.Length==1 && code[0].Chip==root &&
               (code[0].Native!=null || code[0].Region!=null &&
                (!snapshot || root.Template.Table.delayTicks==1 && root.Template.Table.outputDelays==null)))
                single=code[0];
            BindBuses();
            CompileTransfers();
            if(snapshot) BindMixed();
            var layout=new Tree64Layout(code.Length);
            try
            {
                current=new Tree64(layout);
                next=new Tree64(layout);
                calendar=new Calendar(code.Length);
            }
            catch { Dispose(); throw; }
            current.MarkAll();
        }

        // Primitive outputs cut feedback. Sorting only the zero-delay portion
        // rejects ambiguous wire loops without rejecting a latch.
        static void SortRoutes(List<Op> ops)
        {
            var ready=new Queue<Op>();
            var sorted=new List<Op>();
            void Edges(Op op, Action<Op> visit)
            {
                if(op.Resolve!=null) { visit(ops[op.Resolve.Consumer]); return; }
                foreach(var pin in op.Write)
                    foreach(var dest in pin.ConnectedTargetPins)
                        visit(ops[dest.numInputConnections>1 ? dest.Resolver : dest.Consumer]);
            }
            foreach(var op in ops) if(!op.Stage) Edges(op,c=>c.Degree++);
            foreach(var op in ops) if(!op.Stage && op.Degree==0) ready.Enqueue(op);
            while(ready.Count>0)
            {
                var op=ready.Dequeue();
                sorted.Add(op);
                Edges(op,c=>
                {
                    c.Level=Math.Max(c.Level,op.Level+1);
                    if(--c.Degree==0 && !c.Stage) ready.Enqueue(c);
                });
            }
            sorted.AddRange(ops.Where(x=>x.Stage));
            if(sorted.Count!=ops.Count) throw new InvalidDataException("Ambiguous zero-delay routing loop");
            ops.Clear();
            ops.AddRange(sorted);
        }

        internal void Refresh()
        {
            current.MarkAll();
        }

        int position;
        void Reindex(SimChip c)
        {
            Op op=code[c.Entry];
            c.Entry=position;
            spare[position++]=op;
            if(!op.Boundary) return;
            for(int i=c.SubChips.Length-1;i>=0;i--) Reindex(c.SubChips[i]);
            spare[position]=code[c.Exit];
            c.Exit=position++;
        }

        // The surrounding traversal still determines the precise input
        // values and delivery point. A pure island cannot consume PCG draws.
        internal void EvaluateImage(SimChip chip)
        {
            var op=code[chip.Entry];
            if(op.Chip!=chip || op.Native==null) throw new InvalidOperationException("Invalid native image rank");
            op.Native.Evaluate();
            var d=chip.Template;
            for(int i=0;i<chip.OutputPins.Length;i++)
            {
                int index=d.OutputDrivers[i];
                if(index<0) continue;
                var address=d.Ports[index];
                var output=chip.OutputPins[i];
                output.latestSourceID=address[1];
                output.latestSourceParentChipID=index<chip.InputPins.Length ? chip.ID : address[0];
                output.lastUpdatedFrameIndex=Simulator.simulationFrame;
                output.numInputsReceivedThisFrame=1;
            }
        }

        internal void AfterOrderPass(bool reordered)
        {
            if(reordered || reindexChildren)
            {
                reindexChildren=false;
                position=0;
                Reindex(root);
                (code,spare)=(spare,code);
            }
            for(int i=0;i<code.Length;i++)
            {
                var op=code[i];
                SetRank(op,i);
                foreach(var p in op.Write) p.Sent=false;
                op.Region?.Invalidate();
                if(!op.Chip.ImageView) op.Native?.Invalidate();
            }
            current.MarkAll();
            calendar.Clear();
            BindSignals();
            BindBuses();
            CompileTransfers(true);
            BindMixed();
        }

        internal bool CanBatch => !snapshot && code.Length==1 && code[0].Native?.CanBatch==true;
        internal int RunTicks(int count,ref int requests,out uint last)
        {
            bool active=!current.Empty;
            if(active) current.Take(0);
            for(int i=0;i<external.Length;i++)
            {
                uint state=root.InputPins[i].State;
                active|=state!=external[i];
                external[i]=state;
            }
            if(active) Executed++;
            return code[0].Native.RunTicks(count,active,ref requests,out last);
        }

        internal static bool InputEvents=true;
        internal bool CanFreezeInputs => noCallbacks;
        internal static bool CoalesceInputs=Array.IndexOf(Environment.GetCommandLineArgs(),"-scanEachInput")<0;

        // An expanded root has one input boundary. Latch all changes before
        // dispatch, then enqueue that boundary once, even for a full bus.
        bool ScanInputs(SimPin[] pins)
        {
            var saved=external;
            bool changed=false;
            int i=0;
            for(;i<=saved.Length-4;i+=4)
            {
                uint a=pins[i].State,b=pins[i+1].State,c=pins[i+2].State,d=pins[i+3].State;
                if(((a^saved[i])|(b^saved[i+1])|(c^saved[i+2])|(d^saved[i+3]))==0) continue;
                saved[i]=a;
                saved[i+1]=b;
                saved[i+2]=c;
                saved[i+3]=d;
                changed=true;
            }
            for(;i<saved.Length;i++)
            {
                uint value=pins[i].State;
                if(saved[i]==value) continue;
                saved[i]=value;
                changed=true;
            }
            return changed;
        }

        public void Tick(bool frozen=false)
        {
            frozen &= noCallbacks;
            if(single!=null)
            {
                bool changed=!current.Empty;
                if(changed) current.Take(0);
                for(int i=0;i<external.Length;i++)
                {
                    uint level=root.InputPins[i].State;
                    changed|=external[i]!=level;
                    external[i]=level;
                }
                if(changed)
                {
                    Executed++;
                    Full++;
                    if(single.Native!=null) single.Native.Evaluate();
                    else single.Region.Evaluate();
                }
                return;
            }
            if(Simulator.canDynamicReorderThisFrame) order?.Update();
            if(!frozen)
            {
                var pins=root.InputPins;
                if(CoalesceInputs && external.Length>=8)
                {
                    if(ScanInputs(pins)) current.Mark(pins[0].Consumer);
                }
                else for(int i=0;i<external.Length;i++)
                {
                    var p=pins[i];
                    if(external[i]==p.State) continue;
                    external[i]=p.State;
                    current.Mark(p.Consumer);
                }
            }
            if(lastKeys!=SimKeyboardHelper.Keys)
            {
                lastKeys=SimKeyboardHelper.Keys;
                foreach(var op in keys) current.Mark(op.Rank);
            }
            if(period!=Simulator.stepsPerClockTransition)
            {
                period=Simulator.stepsPerClockTransition;
                foreach(var op in clocks) current.Mark(op.Rank);
            }
            calendar.Wake(Simulator.simulationFrame,current,timerRanks);
            foreach(var op in required)
            {
                op.DeliveryOnly=Simulator.FastConflicts && !op.RequiresTick && !current.Contains(op.Rank);
                current.Mark(op.Rank);
            }
            if(compiledBuses) PrepareBuses();
            if(indexed && snapshot)
            {
                // All choices belong to the same tick, including publication.
                decisionSeed=Simulator.Pcg;
                Simulator.Pcg=snapshotAdvance.Apply(decisionSeed);
                ReusedResolutions+=conflicts.Count-resolverCount;
                BusVisits+=resolverCount;
                for(int i=0;i<resolverCount;i++) current.Mark(activeResolvers[i].Rank);
            }
            if(Quiet && current.Empty && (conflicts.Count==0 || indexed) && next.Empty)
            {
                QuietTicks++;
                return;
            }
            if(!indexed && conflicts.Count!=0)
            foreach(var op in conflicts)
            {
                BusVisits++;
                for(int i=0;i<op.Choices.Length;i++) op.Choices[i]=Simulator.RandomBool();
                if(!EventBuses || !Simulator.FastConflicts || !op.Reusable) current.Mark(op.Rank);
                else ReusedResolutions++;
            }
            Drain(false);
            if(snapshot)
            {
                for(int i=0;i<commitCount;i++) Forward(buffer[i],true);
                commitCount=0;
                Drain(true);
            }
            (current,next)=(next,current);
            if(!bound && !snapshot) BindSignals();
        }

        // SimpleDLS only adds later ranks to this tick. Keep the leaf in a
        // local mask so a chain of same-leaf wakes never rebuilds its parents.
        bool IsReady(int rank) => (rank>>6)==activeChunk ? (ready & (1UL<<rank))!=0 : current.Contains(rank);
        void WakeCurrent(int rank)
        {
            if((rank>>6)==activeChunk) ready|=1UL<<rank;
            else current.Mark(rank);
        }

        void Drain(bool publishing)
        {
            bool local=LocalLeaves && noCallbacks && !snapshot && (code.Length>64 || hasFeedback);
            if(!local) { DrainCore(publishing,false); return; }
            try { DrainCore(publishing,true); }
            finally
            {
                // A failed operation has already been taken. Preserve any
                // unvisited ranks just as the per-rank path does.
                while(ready!=0)
                {
                    current.Mark((activeChunk<<6)+Tree64.FirstBit(ready));
                    ready&=ready-1;
                }
                activeChunk=-1;
            }
        }

        void DrainCore(bool publishing,bool local)
        {
            while(!current.Empty)
            {
                int chunk=current.FirstChunk();
                bool full=current.Full(chunk);
                if(full) Full++; else Partial++;
                if(local)
                {
                    activeChunk=chunk;
                    ready=current.TakeChunk(chunk);
                }
                int bit=0;
                do
                {
                    int rank;
                    if(local)
                    {
                        rank=(chunk<<6)+(full ? bit++ : Tree64.FirstBit(ready));
                        ready&=ready-1;
                    }
                    else rank=current.Take(chunk,full ? bit++ : -1);
                    Op op=code[rank];
                    if(op.DeliveryOnly)
                    {
                        op.DeliveryOnly=false;
                        if(compiledBuses) CloseBuses(op); else Deliver(op);
                        continue;
                    }
                    Executed++;
                    if(op.DrawBefore)
                    {
                        Simulator.RandomBool();
                        op.DrawBefore=false;
                    }
                    if(op.Resolve!=null)
                    {
                        if(!Simulator.FastConflicts) op.Reusable=false;
                        ResolveSnapshot(op,publishing);
                        continue;
                    }
                    if(op.BitTable>=0)
                    {
                        if(local && op.FeedbackEnd!=0)
                        {
                            int additional=RunFeedback(op)-1;
                            Executed+=additional;
                            if(full) bit+=additional;
                            continue;
                        }
                        if(local && op.GroupEnd-rank>=8)
                        {
                            int n=op.GroupEnd-rank;
                            ulong mask=(ulong.MaxValue>>(64-n))<<rank;
                            ulong missing=(~ready & mask) & ~(1UL<<rank);
                            if(missing!=0) n=Tree64.FirstBit(missing)-(rank&63);
                            if(n>=8)
                            {
                                ready &= ~((ulong.MaxValue>>(64-n))<<rank);
                                if(full) bit+=n-1;
                                Executed+=n-1;
                                RunGroup(rank,n,op.BitTable);
                                continue;
                            }
                        }
                        StoreBit(op,(uint)(op.BitTable>>(int)BitIndex(op))&1u);
                        Forward(op,false);
                        continue;
                    }
                    if(!op.Boundary)
                    {
                        if(op.Native!=null) op.Native.Evaluate();
                        else if(op.Region!=null)
                            calendar.Schedule(op.TimerId,op.Region.Evaluate());
                        else
                        {
                            Simulator.ProcessBuiltinChip(op.Chip);
                            if(op.Chip.ChipType==ChipType.Pulse)
                                calendar.Schedule(op.TimerId,op.Chip.PulseDue);
                            if(op.Chip.ChipType==ChipType.Clock)
                            {
                                long now=Simulator.simulationFrame;
                                long delta=period>0 ? period-now%period : long.MaxValue;
                                calendar.Schedule(op.TimerId,period<=0 || now>long.MaxValue-delta ? -1 : now+delta);
                            }
                        }
                    }
                    if(snapshot && op.Stage) buffer[commitCount++]=op;
                    else Forward(op,publishing);
                } while(local ? ready!=0 : current.Pending(chunk));
            }
        }

        void Mark(int target,int source,bool publishing)
        {
            bool defer=snapshot ? publishing && code[target].Stage : target<=source;
            if(!snapshot && recurrent.Length!=0 && !defer) code[target].DeliveryOnly=false;
            if(defer) next.Mark(target);
            else WakeCurrent(target);
        }

        void Forward(Op op,bool publishing)
        {
            foreach(var pin in op.Write)
            {
                if((!pin.DrivesConflict || compiledBuses) && pin.Sent && pin.SentValue==pin.State) continue;
                bool changed=!pin.DrivesConflict || !pin.Sent || pin.SentValue!=pin.State;
                pin.Sent=true;
                pin.SentValue=pin.State;
                foreach(var p in pin.ConnectedTargetPins)
                {
                    Links++;
                    if(compiledBuses && p.numInputConnections>1)
                    {
                        Links--;
                        QueueBus(buses[p.BusIndex],op.Rank);
                    }
                    else if(p.Driver!=null)
                    {
                        // A linked input has a fixed author. Keep its ABI field
                        // coherent on delivery, without touching metadata.
                        if(changed)
                        {
                            p.State=pin.State;
                            Mark(p.Consumer,op.Rank,false);
                        }
                    }
                    else if(p.numInputConnections>1)
                    {
                        if(snapshot) Mark(p.Resolver,op.Rank,publishing);
                        else
                        {
                            uint old=p.State;
                            p.ReceiveInput(pin,false);
                            if(old!=p.State) Mark(p.Consumer,op.Rank,false);
                        }
                    }
                    else
                    {
                        uint old=p.State;
                        p.Copy(pin);
                        if(old!=p.State)
                        {
                            if(shortcuts && p.Through && op.Rank<p.Consumer && p.Sent) ForwardThrough(p);
                            else Mark(p.Consumer,op.Rank,publishing);
                        }
                    }
                }
            }
            if(compiledBuses) CloseBuses(op);
        }

        internal void RestoreVisible(SimChip c)
        {
            if(c.SlotView)
            {
                if(!c.Closed || c.ClosedInputs!=null) c.Template.Slots.Execute(c,true);
                return;
            }
            if(!visible.TryGetValue(c,out var level) && c.Entry>=0 && c.Entry<code.Length &&
                code[c.Entry].Chip==c && code[c.Entry].Native is { } block)
                visible[c]=level=new LogicBlock.VisibleLevel(block);
            level?.Publish(c,visible);
            c.Region?.Restore();
        }

        internal void RestoreViews()
        {
            foreach(var op in pulses)
                if(op.Chip.PulseDue>=0) op.Chip.InternalState[1]=(uint)Math.Max(0,op.Chip.PulseDue-Simulator.simulationFrame-1);
            foreach(var region in regions) region.Restore();
            foreach(var block in native) block.Restore();
        }
        public void Dispose()
        {
            DetachSignals();
            calendar?.Dispose();
            current?.Dispose();
            next?.Dispose();
            foreach(var block in native) block.Dispose();
        }
    }
}
