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
        class Op
        {
            internal SimChip Chip;
            internal SimPin[] Read, Write;
            internal bool Stage, Boundary, ExitBoundary, DrawBefore, Pending, Retired;
            internal int Rank, TimerId, Degree, Level, GraphId;
            internal int BitTable=-1,GroupEnd,FeedbackEnd,FeedbackIndex;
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
        readonly string originalName;
        readonly bool snapshot;
        int snapshotOrdinal;
        // An operation object keeps its identity. Only its execution rank
        // changes when order is resolved. The opening prefix is immutable
        // in size and both rank directories grow by appending pages.
        sealed class Ranks : IEnumerable<Op>
        {
            internal readonly Op[] Initial;
            Pages<Op> pages;
            internal int Length { get; private set; }
            internal Ranks(Op[] initial)
            {
                Initial=initial;
                Length=initial.Length;
            }
            internal void Grow(int capacity)
            {
                if(capacity<=Length) return;
                (pages??=new Pages<Op>()).Reserve(capacity-Initial.Length);
                Length=capacity;
            }
            internal Op this[int index]
            {
                get => index<Initial.Length ? Initial[index] : pages[index-Initial.Length];
                set
                {
                    if(index<Initial.Length) Initial[index]=value;
                    else pages[index-Initial.Length]=value;
                }
            }
            internal void Clear(int start,int count)
            {
                int n=Math.Min(count,Initial.Length-start);
                if(n>0) Array.Clear(Initial,start,n);
                for(int i=Math.Max(Initial.Length,start);i<start+count;i++) this[i]=null;
            }
            internal IEnumerable<Op> Range(int start,int count)
            {
                for(int i=start;i<start+count;i++) yield return this[i];
            }
            public IEnumerator<Op> GetEnumerator()=>Range(0,Length).GetEnumerator();
            System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator()=>GetEnumerator();
        }
        Ranks code, spare;
        // SimpleDLS retains room for structural edits in both alternating
        // buffers. Snapshot uses its full base array and separate pages.
        int codeCount;
        IEnumerable<Op> ActiveCode => code.Range(0,codeCount);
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
        public int Count => codeCount + slotCount + (tail==null ? 0 : tail.Live-tail.Retired.Count);
        internal bool OrderedExtension { get; private set; }
        int callbackCount,orderedCallbacks;
        void RetireCallback(Op op)
        {
            if(op.Chip.Template?.Extension is not { } extension) return;
            if(extension.Ordered(op.Chip)) OrderedExtension=--orderedCallbacks!=0;
            noCallbacks=--callbackCount==0;
        }
        internal string LayoutStats => $"{native.Count},{native.Sum(b=>b.VectorLanes)},{native.Sum(b=>b.DirectReads)},{native.Sum(b=>b.SharedReads)}";
        public bool Packed => native.Any(block=>block.Packed);
        internal bool CollapsedRoot => codeCount==1 && !root.IsBuiltin && !code[0].Boundary;
        public EventPlan(SimChip root, bool snapshot,Action checkpoint=null,bool section=false,bool editableRoot=false)
        {
            this.root=root;
            originalName=root.Template?.Source.Name;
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
                if(use && !(editableRoot && c==root))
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
                if(!(editableRoot && c==root) && !snapshot && Simulator.Native && !c.IsBuiltin && c.Template?.Pure==true && !c.Template.Route &&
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
                ops[^1].ExitBoundary=true;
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
                    var resolve=new ResolverOp { Resolve=pin,Read=sources.ToArray(),Write=new[]{pin},Choices=new bool[sources.Count-1],Previous=new uint[sources.Count] };
                    conflicts.Add(resolve);
                    pin.Resolver=ops.Count;
                    ops.Add(resolve);
                }
                SortRoutes(ops);
                // Callback plans still draw every choice in pin order. Only
                // the sparse PCG shortcut requires a callback-free plan.
                splitResolvers=!section && LocalEnabled && EditSnapshotBuses;
                if(splitResolvers || section)
                {
                    ops.RemoveAll(o=>o.Resolve!=null);
                    for(int i=0;i<pins.Count;i++) pins[i].Resolver=i;
                    pinCapacity=pins.Count;
                }
            }
            code=new Ranks(ops.ToArray());
            codeCount=code.Length;
            if(!snapshot) spare=new Ranks(new Op[code.Length]);
            if(selfFeed)
            {
                timerRanks=new int[code.Length];
                order=new LocalOrder(this);
            }
            // Limit recursion in SendShared to a bounded number of levels.
            // Sections, rewired roots without depth information and deep
            // hierarchies keep the general iterative executor.
            if(snapshot && SharedOrder && StableWires && splitResolvers && conflicts.Count==0 &&
               root.Template?.Depth<=64 && codeCount>root.SubChips.Length+2)
                sharedSchedule=new SharedSchedule();
            for(int i=0;i<code.Length;i++)
            {
                Op op=code[i];
                op.TimerId=op.Rank=i;
                if(snapshot && op.Resolve==null) IndexSnapshotWriter(op);
                var extension=op.Chip?.Template?.Extension;
                op.RequiresTick=op.Chip?.ChipType==ChipType.Buzzer || extension?.NeedsTick(op.Chip)==true;
                if(extension!=null)
                {
                    callbackCount++;
                    if(extension.Ordered(op.Chip)) OrderedExtension=++orderedCallbacks!=0;
                }
                if(sharedSchedule!=null && (extension!=null || !sharedSchedule.Include(op,true)))
                    sharedSchedule=null;
                if(timerRanks!=null) timerRanks[i]=i;
                if(op.Resolve!=null) op.Resolve.Resolver=i;
                else foreach(var p in op.Read) p.Consumer=i;
            }
            // A detached child is compiled at its eventual depth. Its parent
            // owns the execution queues and takes over its native resources.
            if(section)
            {
                noCallbacks=callbackCount==0;
                return;
            }
            try
            {
                if(!snapshot && (Simulator.ShareSignals || LocalEnabled)) LinkSignals(checkpoint);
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
            if(splitResolvers) InitializeResolverSlots();
            BindBuses();
            CompileTransfers();
            if(snapshot) BindMixed();
            var layout=new Tree64Layout(code.Length);
            try
            {
                current=new Tree64(layout);
                next=new Tree64(layout);
                calendar=new Calendar(code.Length);
                if(splitResolvers) resolverQueue=new Tree64(layout);
#if ENABLE_MONO
                if(!primedOrder && PrimeOrder && !snapshot && LocalEnabled && StableWires && BranchWires &&
                   SparseOrder && Simulator.ShareSignals && noCallbacks && root.SubChips.Length>=64)
                {
#if SIM_TEST || UNITY_EDITOR
                    long started=MeasureOrder ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
#endif
                    ReadyChildren.Prime();
                    primedOrder=true;
#if SIM_TEST || UNITY_EDITOR
                    if(MeasureOrder) PrimeTicks=System.Diagnostics.Stopwatch.GetTimestamp()-started;
#endif
                }
#endif
            }
            catch { Dispose(); throw; }
            Refresh();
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

        internal void RefreshConfiguration(SimChip owner)
        {
            if((uint)owner.Entry<SnapshotLimit && SnapshotAt(owner.Entry) is { } op && op.Chip==owner)
            {
                MarkSnapshot(op.Rank);
                InvalidateMixed(configuration:true);
            }
            else Refresh();
        }

        internal void Refresh()
        {
            BeforeQueueReset();
            current.MarkPrefix(codeCount);
            if(tail!=null)
            {
                foreach(int rank in tail.Retired) current.Unmark(rank);
                for(int i=0;i<tail.Used;i++)
                    if(tail[tail.Start+i]!=null) tail.Mark(tail.Start+i);
            }
            for(var op=firstResolver;op!=null;op=op.NextPin) QueueResolver(op);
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
#if SIM_TEST || UNITY_EDITOR
            OrderPasses++;
#endif
            ResetStableWires(true);
            if(reordered || reindexChildren)
            {
                reindexChildren=false;
                position=0;
                Reindex(root);
                if(position!=codeCount) throw new InvalidOperationException("Incorrect ordered plan length");
                (code,spare)=(spare,code);
                spare.Clear(0,codeCount);
                scattered=false;
            }
            // Certify independent children while already visiting their
            // outputs. The very first edit may itself add a second driver.
            independentDrivers=LocalDrivers && codeCount==root.SubChips.Length+2 && code[0].Boundary &&
                root.Exit==codeCount-1 && noCallbacks && !rebuildOrder && order==null;
            sharedSchedule=SharedOrder && StableWires && noCallbacks && !rebuildOrder && order==null &&
                recurrent.Length==0 && codeCount>root.SubChips.Length+2 ? new SharedSchedule() : null;
            for(int i=0;i<codeCount;i++)
            {
                var op=code[i];
                SetRank(op,i);
                if(sharedSchedule!=null && !sharedSchedule.Include(op)) sharedSchedule=null;
                if(independentDrivers && !op.Boundary)
                {
                    independentDrivers=IndependentCandidate(op);
                    op.Degree=0;
                }
                foreach(var p in op.Write)
                {
                    p.Sent=false;
                    if(independentDrivers && !op.Boundary)
                        foreach(var target in p.ConnectedTargetPins)
                            if(target.parentChip!=root || target.numInputConnections!=1) independentDrivers=false;
                }
                op.Region?.Invalidate();
                if(!op.Chip.ImageView) op.Native?.Invalidate();
            }
            if(rebuildOrder)
            {
                rebuildOrder=false;
                if(buffer.Length<codeCount) Array.Resize(ref buffer,code.Length);
                timerRanks=new int[code.Length];
                for(int i=0;i<codeCount;i++) code[i].TimerId=timerRanks[i]=i;
                order=new LocalOrder(this);
            }
#if SIM_TEST || UNITY_EDITOR
            long start=ProfileDrivers ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
#endif
            current.MarkPrefix(codeCount);
            if(!next.Empty) next.MarkPrefix(0);
#if SIM_TEST || UNITY_EDITOR
            if(ProfileDrivers) DriverPrefix+=System.Diagnostics.Stopwatch.GetTimestamp()-start;
#endif
            calendar.Clear();
            BindSignals();
#if SIM_TEST || UNITY_EDITOR
            if(ProfileDrivers) start=System.Diagnostics.Stopwatch.GetTimestamp();
#endif
            BindBuses();
#if SIM_TEST || UNITY_EDITOR
            if(ProfileDrivers) DriverBind+=System.Diagnostics.Stopwatch.GetTimestamp()-start;
#endif
            CompileTransfers(true);
            BindMixed();
        }

        internal bool CanBatch => !snapshot && codeCount==1 && code[0].Native?.CanBatch==true;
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
            if(snapshot && sharedActive && next.Empty && !current.Full(0))
            {
                SharedSnapshotTick(frozen);
                return;
            }
            if(wireOrder==WireOrder.Rotate && !frozen && TryInputLeaf()) return;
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
#if SIM_TEST || UNITY_EDITOR
                PortSamples+=inputPorts?.Pins!=null ? inputPorts.Count : pins.Length;
#endif
                if(inputPorts?.Pins!=null)
                {
                    // The entry boundary sends every connected input together.
                    // A new wire clears Sent even if its voltage did not change.
                    bool changed=false;
                    for(int i=0;i<inputPorts.Count;i++)
                    {
                        var pin=inputPorts.Pins[i];
                        changed|=!pin.Sent || pin.SentValue!=pin.State;
                    }
                    if(changed) current.Mark(0);
                }
                else if(CoalesceInputs && external.Length>=8)
                {
                    if(ScanInputs(pins)) MarkSnapshot(pins[0].Consumer);
                }
                else for(int i=0;i<external.Length;i++)
                {
                    var p=pins[i];
                    if(external[i]==p.State) continue;
                    external[i]=p.State;
                    MarkSnapshot(p.Consumer);
                }
            }
            if(lastKeys!=SimKeyboardHelper.Keys)
            {
                lastKeys=SimKeyboardHelper.Keys;
                foreach(var op in keys) current.Mark(op.Rank);
                if(tail!=null) foreach(var op in tail.Keys) tail.Mark(op.Rank);
            }
            if(period!=Simulator.stepsPerClockTransition)
            {
                period=Simulator.stepsPerClockTransition;
                foreach(var op in clocks) current.Mark(op.Rank);
                if(tail!=null) foreach(var op in tail.Clocks) tail.Mark(op.Rank);
            }
#if SIM_TEST || UNITY_EDITOR
            int scheduled=calendar.Count;
#endif
            calendar.Wake(Simulator.simulationFrame,current,timerRanks);
#if SIM_TEST || UNITY_EDITOR
            OrderedTimerWakes+=scheduled-calendar.Count;
#endif
            if(tail!=null)
            {
                tail.Timers.WakePages(Simulator.simulationFrame,tail.Stages,tail.Generations);
                foreach(var op in tail.Required) tail.Mark(op.Rank);
            }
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
                ReusedResolutions+=ConflictCount-resolverCount;
                BusVisits+=resolverCount;
                if(splitResolvers)
                {
                    for(var op=activeHead;op!=null;op=op.NextActive) QueueResolver(op);
                }
                else for(int i=0;i<resolverCount;i++) current.Mark(activeResolvers[i].Rank);
            }
            if(Quiet && current.Empty && !ExtraReady && queuedResolvers==0 && (ConflictCount==0 || indexed) && next.Empty)
            {
                QuietTicks++;
                return;
            }
            if(!indexed && ConflictCount!=0)
            {
                if(splitResolvers)
                {
                    for(var op=firstResolver;op!=null;op=op.NextPin) DrawChoices(op);
                }
                else foreach(var op in conflicts) DrawChoices(op);
            }
            Drain(false);
            if(snapshot)
            {
                for(int i=0;i<commitCount;i++)
                {
                    Forward(buffer[i],true);
                    buffer[i]=null;
                }
                commitCount=0;
                Drain(true);
                if(tail!=null) (tail.Stages,tail.Later)=(tail.Later,tail.Stages);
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
            exitScheduled=false;
            // Resuming a mixed batch marks all ranks. In Snapshot the sorted
            // routes can only wake later readers before the stage barrier.
            // Keep the publication pass and independently queued resolvers
            // on their normal paths.
            bool local=LocalLeaves && noCallbacks && (codeCount>64 || hasFeedback) &&
                (!snapshot || !publishing && RecoverSnapshotBatches && Mixed!=null &&
                 tail==null && ConflictCount==0);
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
            while(!current.Empty || queuedResolvers!=0 || ExtraReady)
            {
                // Resolve all inputs of a route before its read. Stage inputs
                // share one barrier, before any device changes its outputs.
                int selected=-1;
                if(tail!=null && (ExtraReady || queuedResolvers!=0))
                {
                    selected=TakeSectionWork(publishing);
                    if(selected<0) continue;
                }
                else if(queuedResolvers!=0 && (current.Empty || resolverQueue.FirstRank()<=current.FirstRank()))
                {
                    DrainResolvers(publishing,resolverQueue.FirstRank());
                    continue;
                }
                int chunk=selected<0 ? current.FirstChunk() : -1;
                bool full=selected<0 && current.Full(chunk);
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
                    if(selected>=0) rank=selected;
                    else if(local)
                    {
                        rank=(chunk<<6)+(full ? bit++ : Tree64.FirstBit(ready));
                        ready&=ready-1;
                    }
                    else rank=current.Take(chunk,full ? bit++ : -1);
                    Op op=SnapshotAt(rank);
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
                            int additional=(feedback==null ? RunFeedback(op) : RunBoundFeedback(op))-1;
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
                            ScheduleTimer(op,op.Region.Evaluate());
                        else
                        {
                            Simulator.ProcessBuiltinChip(op.Chip);
                            if(op.Chip.ChipType==ChipType.Pulse)
                                ScheduleTimer(op,op.Chip.PulseDue);
                            if(op.Chip.ChipType==ChipType.Clock)
                            {
                                long now=Simulator.simulationFrame;
                                long delta=period>0 ? period-now%period : long.MaxValue;
                                ScheduleTimer(op,period<=0 || now>long.MaxValue-delta ? -1 : now+delta);
                            }
                        }
                    }
                    if(snapshot && op.Stage)
                    {
                        // The value remains observable on its owner. A stage
                        // with no receivers has no deferred delivery to make.
                        if(local && op.Write.Length==1)
                        {
                            var pin=op.Write[0];
                            if(pin.ConnectedTargetPins.Length==0)
                            {
                                pin.Sent=true;
                                pin.SentValue=pin.State;
                                continue;
                            }
                        }
                        if(commitCount==buffer.Length) Array.Resize(ref buffer,checked(buffer.Length*2));
                        buffer[commitCount++]=op;
                    }
                    else Forward(op,publishing);
                } while(local ? ready!=0 : selected<0 && queuedResolvers==0 && !ExtraReady && current.Pending(chunk));
            }
        }

        void Mark(int target,int source,bool publishing)
        {
            if(target>=codeCount)
            {
                if(publishing && tail[target].Stage) tail.Later.Mark(target-tail.Start);
                else tail.Mark(target);
                return;
            }
            bool defer=snapshot ? publishing && code[target].Stage : target<=source;
            if(!snapshot && recurrent.Length!=0 && !defer) code[target].DeliveryOnly=false;
            if(defer) next.Mark(target);
            else WakeCurrent(target);
        }

        void Forward(Op op,bool publishing)
        {
            var pins=op.Write;
            int count=pins.Length;
            if(op.Boundary)
            {
                // Indexed root outputs have no outgoing wires. The producer
                // already copied their value and author before this boundary.
                if(op.ExitBoundary && outputPorts!=null) return;
                if(!op.ExitBoundary && inputPorts?.Pins!=null)
                {
                    pins=inputPorts.Pins;
                    count=inputPorts.Count;
                }
#if SIM_TEST || UNITY_EDITOR
                if(op.Chip==root) PortWrites+=count;
#endif
            }
            for(int i=0;i<count;i++)
            {
                var pin=pins[i];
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
                        if(splitResolvers) QueueResolver(ResolverAt(p.Resolver));
                        else if(snapshot) Mark(p.Resolver,op.Rank,publishing);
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
                c.Region?.FlushBit();
                if(!c.Closed || c.ClosedInputs!=null) c.Template.Slots.Execute(c,true);
                return;
            }
            if(!visible.TryGetValue(c,out var level) && c.Entry>=0 && c.Entry<codeCount &&
                code[c.Entry]?.Chip==c && code[c.Entry].Native is { } block)
                visible[c]=level=new LogicBlock.VisibleLevel(block);
            level?.Publish(c,visible);
            c.Region?.Restore();
        }

        internal void RestoreViews()
        {
            foreach(var op in pulses)
                if(op.Chip.PulseDue>=0) op.Chip.InternalState[1]=(uint)Math.Max(0,op.Chip.PulseDue-Simulator.simulationFrame-1);
            if(tail!=null)
            {
                foreach(var op in tail.Pulses)
                    if(op.Chip.PulseDue>=0) op.Chip.InternalState[1]=(uint)Math.Max(0,op.Chip.PulseDue-Simulator.simulationFrame-1);
                foreach(var region in tail.Regions) region.Restore();
            }
            foreach(var region in regions) region.Restore();
            foreach(var block in native) block.Restore();
        }
        public void Dispose()
        {
            FlushFeedback();
            routes=null;
            DetachSignals();
            readyChildren?.Dispose();
            nestedReady?.Dispose();
            tail?.Dispose();
            resolverQueue?.Dispose();
            calendar?.Dispose();
            current?.Dispose();
            next?.Dispose();
            foreach(var block in native) block.Dispose();
        }
    }
}
