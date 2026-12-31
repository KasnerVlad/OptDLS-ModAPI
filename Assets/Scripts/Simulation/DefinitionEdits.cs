using System;
using System.Collections.Generic;
using System.Linq;
using DLS.Description;

namespace DLS.Simulation
{
    internal sealed partial class EventPlan
    {
        internal static bool RelinkDefinitions=Array.IndexOf(Environment.GetCommandLineArgs(),"-rebuildDefinitions")<0;
        internal int RelinkedAdditions, RelinkedPorts, RelinkedWires, RelinkedRemovals, RelinkedInstances, RelinkedDefinitions;

        internal static bool SharedOrder=Array.IndexOf(Environment.GetCommandLineArgs(),"-orderedDefinitions")<0;

        // A boundary-only hierarchy has no peer edges: all children are ready
        // at entry. The public order still rotates and every connected pin
        // still receives a timestamp, even when its value does not change.
        // Collect these obligations during the existing full order pass.
        sealed class SharedSchedule
        {
            internal readonly List<SimChip> Rotations=new();
            internal readonly List<SimPin> Receivers=new();

            internal bool Include(Op op,bool snapshot=false)
            {
                if(op.Resolve!=null || op.DrawBefore || op.RequiresTick || op.Chip.numInputsReady!=0) return false;
                if(snapshot && !op.Boundary && !op.Stage) return false;
                if(op.Boundary)
                {
                    if(!snapshot && !op.ExitBoundary && op.Chip.SubChips.Length>1) Rotations.Add(op.Chip);
                }
                else if(!IndependentCandidate(op) && !(op.Chip.ChipType==ChipType.dev_Ram_8Bit &&
                    op.Chip.IsBuiltin && !op.RequiresTick && op.Native==null && op.Region==null)) return false;
                foreach(var source in op.Write)
                foreach(var pin in source.ConnectedTargetPins)
                {
                    // Child entry/exit indices are final before SetRank updates pin consumers.
                    var scope=source.isInput ? op.Chip : op.Chip.Parent;
                    if(pin.numInputConnections!=1 || source.Width!=pin.Width ||
                       scope!=(pin.isInput ? pin.parentChip.Parent : pin.parentChip) ||
                       !source.isInput && pin.isInput) return false;
                    if(!snapshot) Receivers.Add(pin);
                }
                return true;
            }
        }

        SharedSchedule sharedSchedule;
        bool sharedPending,sharedActive;
        internal object SharedViewKey(SimChip chip) => sharedActive && chip==root ? sharedSchedule : null;

        internal void DropSharedSchedule()
        {
            sharedSchedule=null;
            sharedPending=sharedActive=false;
        }

        // Snapshot has a read barrier before stage outputs are delivered.
        // Here no output can reach another stage: input edges descend the
        // hierarchy and output edges only ascend. Forwarding along a boundary
        // is therefore independent of every other stage's sampled values.
        void SendShared(SimPin source)
        {
            if(source.Sent && source.SentValue==source.State) return;
            source.Sent=true;
            source.SentValue=source.State;
            foreach(var target in source.ConnectedTargetPins)
            {
                Links++;
                uint old=target.State;
                target.Copy(source);
                if(old==target.State) continue;
                if(code[target.Consumer].Stage) current.Mark(target.Consumer);
                else SendShared(target);
            }
        }

        // The certificate excludes extensions, resolvers, combinational
        // primitives, tail pages, deferred writes and keyboard sampling.
        void SharedSnapshotTick(bool frozen)
        {
            if(!frozen)
            {
                for(int i=0;i<external.Length;i++)
                {
                    var pin=root.InputPins[i];
                    if(external[i]==pin.State) continue;
                    external[i]=pin.State;
                    SendShared(pin);
                }
            }
            if(period!=Simulator.stepsPerClockTransition)
            {
                period=Simulator.stepsPerClockTransition;
                foreach(var clock in clocks) current.Mark(clock.Rank);
            }
            long now=Simulator.simulationFrame;
#if SIM_TEST || UNITY_EDITOR
            int scheduled=calendar.Count;
#endif
            calendar.Wake(now,current);
#if SIM_TEST || UNITY_EDITOR
            OrderedTimerWakes+=scheduled-calendar.Count;
            SharedTicks++;
#endif
            if(current.Empty) QuietTicks++;
            while(!current.Empty)
            {
                int chunk=current.FirstChunk();
                Partial++;
                do
                {
                    var op=code[current.Take(chunk)];
                    Executed++;
                    if(op.Stage)
                    {
                        Simulator.ProcessBuiltinChip(op.Chip);
                        if(op.Chip.ChipType==ChipType.Pulse) ScheduleTimer(op,op.Chip.PulseDue);
                        if(op.Chip.ChipType==ChipType.Clock)
                        {
                            long delta=period>0 ? period-now%period : long.MaxValue;
                            ScheduleTimer(op,period<=0 || now>long.MaxValue-delta ? -1 : now+delta);
                        }
                    }
                    foreach(var pin in op.Write) SendShared(pin);
                } while(current.Pending(chunk));
            }
        }
#if SIM_TEST || UNITY_EDITOR
        internal long SharedTicks,SharedCopies,SharedStamps,SharedChecks;
        internal string SharedFallback;
#endif
        bool TrySharedStep()
        {
            if(!sharedPending || sharedSchedule==null || !SharedOrder || !StableWires) return false;
            sharedPending=false;
            Tick();
            foreach(var owner in sharedSchedule.Rotations)
            {
                var list=owner.SubChips;
                var first=list[0];
                Array.Copy(list,1,list,0,list.Length-1);
                list[^1]=first;
#if SIM_TEST || UNITY_EDITOR
                SharedCopies+=list.Length;
#endif
            }
            foreach(var target in sharedSchedule.Receivers) Stamp(target);
            reindexChildren=true;
#if SIM_TEST || UNITY_EDITOR
            SharedTicks++;
            SharedStamps+=sharedSchedule.Receivers.Count;
#endif
            return true;
        }

        // Match the live endpoints, not just pin numbers. Each old receiver
        // must have exactly one new source in the same owner. A boundary
        // input can only trace back to root inputs in this schedule, so no
        // graph row, driver draw, phase, deadline or subscriber rank changes.
        string SharedRefusal(List<(SimChip owner,SimChip parent,Definition next,DefinitionDelta delta)> instances)
        {
            if(!SharedOrder || !StableWires) return "disabled";
            if(sharedSchedule==null || !snapshot && !canCheckWires || pendingEdit!=StableEdit.None ||
               order!=null || rebuildOrder || routes!=null || journal==null ||
               Simulator.needsOrderPass && !sharedPending && !snapshot) return "unproven hierarchy";
            int changes=0;
            foreach(var (owner,_,_,delta) in instances)
            {
                if(delta.Ports || delta.Removed.Count!=0 || delta.Inserted.Count!=0)
                    return "layout or placement";
                if(delta.Drop.Count==0 && delta.Add.Count==0) continue;
                if(owner==root || delta.Drop.Count!=delta.Add.Count) return "receiver set";
                var targets=new HashSet<SimPin>();
                bool Match(WireDescription wire,bool old)
                {
                    var source=owner.GetSimPinFromAddress(wire.SourcePinAddress);
                    var target=owner.GetSimPinFromAddress(wire.TargetPinAddress);
#if SIM_TEST || UNITY_EDITOR
                    SharedChecks++;
#endif
                    if(source.parentChip!=owner || !source.isInput || !target.isInput ||
                       target.parentChip.Parent!=owner || target.numInputConnections!=1 ||
                       target.Width!=source.Width || code[target.Consumer].Boundary ||
                       owner.Entry>=target.Consumer || target.Driver!=null) return false;
                    return old ? target.Sources==source && targets.Add(target) : targets.Remove(target);
                }
                foreach(var wire in delta.Drop) if(!Match(wire,true)) return "old driver";
                foreach(var wire in delta.Add) if(!Match(wire,false)) return "new driver";
                changes+=delta.Add.Count;
            }
            return changes==0 ? "no source edits" : null;
        }

        void RelinkSources(List<(SimChip owner,SimChip parent,Definition next,DefinitionDelta delta)> instances,
            bool dependencies)
        {
            foreach(var (owner,_,nextDefinition,delta) in instances)
            {
                owner.Template=owner==root && dependencies ? null : nextDefinition;
                foreach(var wire in delta.Drop)
                {
                    var source=owner.GetSimPinFromAddress(wire.SourcePinAddress);
                    var target=owner.GetSimPinFromAddress(wire.TargetPinAddress);
                    uint sample=target.State;
                    owner.DisconnectPins(source,target);
                    if(snapshot)
                    {
                        // The stage keeps its last sample until the new writer
                        // delivers. Do not expose a transient disconnected pin.
                        target.State=sample;
                        source.Sent=false;
                    }
                    else PatchBatch(source,target,false);
                }
                foreach(var wire in delta.Add)
                {
                    var source=owner.GetSimPinFromAddress(wire.SourcePinAddress);
                    var target=owner.GetSimPinFromAddress(wire.TargetPinAddress);
                    owner.ConnectPins(source,target);
                    if(snapshot) target.SnapshotSource=source;
                    else PatchBatch(source,target,true);
                    // BeginScheduleEdit already discarded compiled routes.
                    // A larger fan-out may exceed the old fork stack.
                    source.Through=false;
                    source.Sent=false;
                    RememberWork(code[owner.Entry]);
                    RememberWork(code[target.Consumer]);
                    current.Mark(owner.Entry);
                    current.Mark(target.Consumer);
                }
                RelinkedWires+=delta.Drop.Count+delta.Add.Count;
            }
            LocalChanges+=RelinkedWires;
            sharedActive=true;
            sharedPending=!snapshot;
            // Hierarchical Snapshot batches own flattened source ranges.
            // They cannot reuse the per-gate patcher for SimpleDLS.
            if(snapshot) InvalidateMixed();

            // Nodes in the batch plan can have different ranks. TryWire
            // checks those independently; never keep a half-patched batch.
            void PatchBatch(SimPin source,SimPin target,bool add)
            {
                if(Mixed!=null && !Mixed.TryWire(source,target,add))
                {
                    InvalidateMixed();
                    mixedPending=true;
                }
            }
        }

        // Resolve a definition pair once. The same difference applies at
        // every placement, even when SimpleDLS has permuted its children.
        sealed class DefinitionDelta
        {
            internal readonly List<(int id,Definition next)> Changed=new();
            internal readonly List<int> Removed=new(), Inserted=new();
            internal readonly HashSet<int> NewIds=new();
            internal readonly List<WireDescription> Drop=new(), Add=new();
            internal bool Ports;
            internal List<(SimPin source,bool[] replaced)> RestoreOrder;

            internal void RestoreFanouts()
            {
                if(RestoreOrder==null) return;
                foreach(var (source,replaced) in RestoreOrder)
                {
                    // Unchanged targets survived the detach. New targets were
                    // appended in their original relative order.
                    int kept=0,added=replaced.Count(change=>!change);
                    var targets=new SimPin[replaced.Length];
                    var ids=source.EdgeGenerations==null ? null : new long[replaced.Length];
                    for(int i=0;i<targets.Length;i++)
                    {
                        int slot=replaced[i] ? added++ : kept++;
                        targets[i]=source.ConnectedTargetPins[slot];
                        if(ids!=null) ids[i]=source.EdgeGenerations[slot];
                    }
                    source.ConnectedTargetPins=targets;
                    source.EdgeGenerations=ids;
                }
            }
#if SIM_TEST || UNITY_EDITOR
            internal int Examined;
#endif

            internal bool Compare(Definition before,Definition after,Func<int,bool> collapsed)
            {
                var a=before.Source;
                var b=after.Source;
                if(before.Placements==null || before.Routes==null ||
                   a.ChipType!=ChipType.Custom || b.ChipType!=ChipType.Custom ||
                   !ChipDescription.NameMatch(a.Name,b.Name)) return false;

                bool SameLayout(Definition x,Definition y)
                {
                    if(x.BoundaryPins!=y.BoundaryPins) return false;
                    for(int i=0;i<x.BoundaryPins;i++)
                        if(!x.Ports[i].AsSpan().SequenceEqual(y.Ports[i])) return false;
                    return true;
                }
                // Do not compare every NAND and every unchanged route in a
                // host whose only change is a new version of a dependency.
                // Changed layouts and opaque replacements need the wire diff.
                bool OnlyDependencies()
                {
                    if(before.SourceHash==null || before.SourceHash!=after.SourceHash ||
                       before.DependencyGroups==null || before.Children.Length!=after.Children.Length) return false;
                    var changed=new List<int>();
                    foreach(var group in before.DependencyGroups)
                    {
#if SIM_TEST || UNITY_EDITOR
                        Examined++;
#endif
                        int first=group[0];
                        var old=before.Children[first];
                        var next=after.Children[first];
                        if(old.Hash==next.Hash) continue;
                        if(old.Source.ChipType!=ChipType.Custom || next.Source.ChipType!=ChipType.Custom ||
                           !SameLayout(old,next)) return false;
                        foreach(int index in group)
                        {
                            if(collapsed(before.Placements[index].id)) return false;
                            changed.Add(index);
                        }
                    }
                    // Preserve allocation and RNG order across interleaved types.
                    changed.Sort();
                    foreach(int index in changed) Changed.Add((after.Placements[index].id,after.Children[index]));
                    return true;
                }
                if(OnlyDependencies()) return true;
#if SIM_TEST || UNITY_EDITOR
                Examined+=before.Placements.Length+after.Placements.Length;
#endif
                Ports=!SameLayout(before,after);
                var replaced=new HashSet<int>();
                var positions=new Dictionary<int,int>();
                if(b.SubChips.Length!=0)
                    for(int i=0;i<before.Placements.Length;i++) positions.Add(before.Placements[i].id,i);
                for(int j=0;j<b.SubChips.Length;j++)
                {
                    var sub=b.SubChips[j];
                    if(positions.TryGetValue(sub.ID,out int i))
                    {
                        var old=before.Children[i];
                        var next=after.Children[j];
                        if((old.Hash==next.Hash || !collapsed(sub.ID)) &&
                           ChipDescription.NameMatch(old.Source.Name,sub.Name) &&
                           before.Placements[i].state.AsSpan().SequenceEqual(sub.InternalData))
                        {
                            positions.Remove(sub.ID);
                            if(old.Hash!=next.Hash)
                            {
                                Changed.Add((sub.ID,next));
                                if(!SameLayout(old,next)) replaced.Add(sub.ID);
                            }
                            continue;
                        }
                    }
                    if(!positions.ContainsKey(sub.ID)) NewIds.Add(sub.ID);
                    replaced.Add(sub.ID);
                    Inserted.Add(j);
                }
                foreach(var sub in before.Placements)
                    if(b.SubChips.Length==0 || positions.ContainsKey(sub.id)) Removed.Add(sub.id);
                if(Ports)
                {
                    for(int i=0;i<before.BoundaryPins;i++) replaced.Add(before.Ports[i][0]);
                    for(int i=0;i<after.BoundaryPins;i++) replaced.Add(after.Ports[i][0]);
                }

                // Multiple copies of an edge are separate PCG inputs.
                // Retain an unchanged prefix of each fan-out in wire order.
                // Description objects can be edited and saved in place.
                // Read the old endpoints from the compiled binding layout.
                int boundary=before.BoundaryPins;
                PinAddress Address(int index)
                {
                    var pin=before.Ports[index];
                    return new PinAddress(pin[0],index<boundary ? 0 : pin[1]);
                }
                var original=before.Routes.Select(pair=>new WireDescription {
                    SourcePinAddress=Address(pair[0]),TargetPinAddress=Address(pair[1])
                }).ToLookup(w=>w.SourcePinAddress,w=>w);
                var revised=b.Wires.ToLookup(w=>w.SourcePinAddress,w=>w);
                foreach(var source in original.Select(g=>g.Key).Union(revised.Select(g=>g.Key)))
                {
                    var left=original[source].ToArray();
                    var right=revised[source].ToArray();
                    int k=0;
                    while(k<left.Length && k<right.Length && !replaced.Contains(source.PinOwnerID) &&
                          !replaced.Contains(left[k].TargetPinAddress.PinOwnerID) &&
                          PinAddress.Equals(left[k].TargetPinAddress,right[k].TargetPinAddress)) k++;
                    // RemoveConnection removes the first matching edge. A
                    // duplicate straddling the split would reorder the prefix.
                    if(k>0 && k<left.Length)
                    {
                        var removedTargets=new HashSet<PinAddress>();
                        for(int i=k;i<left.Length;i++) removedTargets.Add(left[i].TargetPinAddress);
                        for(int i=0;i<k;i++)
                            if(removedTargets.Contains(left[i].TargetPinAddress)) { k=0; break; }
                    }
                    for(int i=k;i<left.Length;i++) Drop.Add(left[i]);
                    for(int i=k;i<right.Length;i++) Add.Add(right[i]);
                }
                return true;
            }
        }

        // Commands invalidate the root compilation, but leave all actual
        // child templates and pins in the running hierarchy. Reconstruct only
        // this level's address layout when a subsequent library edit needs it.
        Definition EditedLayout(Definition updated)
        {
            if(root.ImageView || root.IsBuiltin || updated.Source.ChipType!=ChipType.Custom ||
               originalName!=null && !ChipDescription.NameMatch(originalName,updated.Source.Name)) return null;
            var children=root.SubChips;
            var layout=new Definition { Source=updated.Source, Children=new Definition[children.Length],
                Placements=new (int,uint[])[children.Length], BoundaryPins=root.InputPins.Length+root.OutputPins.Length };
            var config=updated.Placements.ToDictionary(s=>s.id,s=>s.state);
            var addresses=new Dictionary<SimPin,int>();
            var ports=new List<int[]>();
            var routes=new List<int[]>();
            var writers=new List<SimPin>();
            void Bind(SimPin[] pins,bool own,bool source)
            {
                foreach(var pin in pins)
                {
                    addresses.Add(pin,ports.Count);
                    ports.Add(new[]{own ? pin.ID : pin.parentChip.ID,pin.ID,pin.Width,source ? 1 : 0});
                    if(source) writers.Add(pin);
                }
            }
            Bind(root.InputPins,true,true);
            Bind(root.OutputPins,true,false);
            for(int i=0;i<children.Length;i++)
            {
                var child=children[i];
                if(child.Template==null) return null;
                layout.Children[i]=child.Template;
                // Instance configuration commands have already run in the
                // same queue prefix. Dynamic RAM is never serialized config.
                layout.Placements[i]=(child.ID,config.GetValueOrDefault(child.ID));
                Bind(child.InputPins,false,false);
                Bind(child.OutputPins,false,true);
            }
            foreach(var writer in writers)
                foreach(var target in writer.ConnectedTargetPins)
                {
                    if(!addresses.TryGetValue(target,out int receiver)) return null;
                    routes.Add(new[]{addresses[writer],receiver});
                }
            layout.Ports=ports.ToArray();
            layout.Routes=routes.ToArray();
            return layout;
        }

#if SIM_TEST || UNITY_EDITOR
        internal int ComparedPlacements;
#endif
        internal bool CanRefreshDependencies => LocalEnabled && RelinkDefinitions &&
            (snapshot ? splitResolvers && commitCount==0 : Graph!=null || CollapsedRoot);

        // Indirect library edits keep the interface of each direct parent.
        // The root may contain unsaved placements and wires, so never replace
        // it with its last saved description. Only folded parents need new
        // operations and reconnection of their incident wires.
        DefinitionDelta Dependencies(DefinitionCompiler compiler,SubChipDescription[] placements,out Definition patch)
        {
            var delta=new DefinitionDelta();
            var children=new Definition[placements.Length];
            patch=new Definition { Children=children, Source=new ChipDescription { SubChips=placements } };
            var sources=new HashSet<SimPin>();
            for(int i=0;i<placements.Length;i++)
            {
                var sub=placements[i];
                var child=root.GetSubChipFromID(sub.ID);
                var next=children[i]=compiler.CompileDependency(sub.Name);
                if(child.Template?.Hash==next.Hash) continue;
                Simulator.ReserveDepth(1+next.Depth);
                if(SnapshotAt(child.Entry).Boundary)
                {
                    delta.Changed.Add((child.ID,next));
                    continue;
                }
                delta.Removed.Add(child.ID);
                delta.Inserted.Add(i);
                foreach(var input in child.InputPins) input.CollectSources(sources);
                foreach(var output in child.OutputPins) sources.Add(output);
            }
            if(delta.Removed.Count==0) return delta;
            var replaced=new HashSet<int>(delta.Removed);
            PinAddress Address(SimPin pin) => pin.parentChip==root ? new PinAddress(pin.ID,0)
                : new PinAddress(pin.parentChip.ID,pin.ID);
            foreach(var source in sources)
            {
                bool all=replaced.Contains(source.parentChip.ID);
                bool changed=false,restore=false;
                foreach(var target in source.ConnectedTargetPins)
                {
                    if(!all && !replaced.Contains(target.parentChip.ID))
                    {
                        restore|=changed;
                        continue;
                    }
                    changed=true;
                    var wire=new WireDescription { SourcePinAddress=Address(source),TargetPinAddress=Address(target) };
                    delta.Drop.Add(wire);
                    delta.Add.Add(wire);
                }
                if(restore)
                    (delta.RestoreOrder??=new List<(SimPin,bool[])>()).Add((source,
                        source.ConnectedTargetPins.Select(p=>replaced.Contains(p.parentChip.ID)).ToArray()));
            }
            return delta;
        }

        internal bool TryRelink(Definition updated,SimulationRandom staged=null,
            DefinitionCompiler compiler=null,SubChipDescription[] dependencies=null)
        {
            RelinkedAdditions=RelinkedPorts=RelinkedWires=RelinkedRemovals=RelinkedInstances=RelinkedDefinitions=0;
            bool Reject(string reason) { EditFallback=reason; return false; }
            if(!LocalEnabled || !RelinkDefinitions || single!=null ||
               (snapshot ? !splitResolvers || commitCount!=0 : Graph==null))
                return Reject("definition requires an expanded editable plan");
            var differences=new Dictionary<(Definition,Definition),DefinitionDelta>();
            var instances=new List<(SimChip owner,SimChip parent,Definition next,DefinitionDelta delta)>();
            var sections=new List<(SimChip owner,EventPlan section)>();
            SimulationRandom random=staged;
            var removed=new List<SimChip>();
            bool Inspect(SimChip owner,Definition nextDefinition,SimChip parent=null)
            {
                DefinitionDelta delta;
                if(owner==root && dependencies!=null)
                    delta=Dependencies(compiler,dependencies,out nextDefinition);
                else
                {
                    var previous=owner.Template ?? (owner==root ? EditedLayout(nextDefinition) : null);
                    if(previous==null || owner.ImageView || owner.Closed || owner.Region!=null ||
                       SnapshotAt(owner.Entry) is not { Boundary:true } entry || entry.Chip!=owner) return false;
                    if(!differences.TryGetValue((previous,nextDefinition),out delta))
                    {
                        delta=new DefinitionDelta();
                        if(!delta.Compare(previous,nextDefinition,id=>
                        {
                            var child=owner.TryGetSubChipFromID(id).chip;
                            return child!=null && !SnapshotAt(child.Entry).Boundary;
                        })) return false;
                        differences.Add((previous,nextDefinition),delta);
                    }
                }
                instances.Add((owner,parent,nextDefinition,delta));
                foreach(int i in delta.Inserted)
                {
                    var sub=nextDefinition.Source.SubChips[i];
                    random??=Simulator.rng.Fork();
                    var child=DefinitionCompiler.Instantiate(nextDefinition.Children[i],sub.ID,sub.InternalData,random:random);
                    var section=new EventPlan(child,snapshot,section:true);
                    sections.Add((owner,section));
                }
                foreach(var (id,childDefinition) in delta.Changed)
                {
                    var child=owner.TryGetSubChipFromID(id).chip;
                    if(child==null || !Inspect(child,childDefinition,owner)) return false;
                }
                foreach(int id in delta.Removed)
                {
                    var child=owner.TryGetSubChipFromID(id).chip;
                    if(child==null || SnapshotAt(child.Entry)?.Chip!=child) return false;
                    removed.Add(child);
                }
                return true;
            }

            try
            {
                if(!Inspect(root,updated)) return Reject("definition layout or execution boundary changed");
                foreach(var (owner,_,_,_) in instances) EditTransaction.Current?.Save(owner);
                string refusal=SharedRefusal(instances);
#if SIM_TEST || UNITY_EDITOR
                SharedFallback=refusal;
#endif
                if(refusal==null) RelinkSources(instances,dependencies!=null);
                else if(!ApplyGeneral()) return false;
                EditTransaction.Current?.CheckRevision();
#if SIM_TEST || UNITY_EDITOR
                ComparedPlacements=differences.Values.Sum(d=>d.Examined);
                Simulator.EditFault?.Invoke();
#endif
                if(staged==null && random!=null) Simulator.rng.CopyFrom(random);
                RelinkedDefinitions=differences.Count;
                RelinkedInstances=instances.Count;
                RelinkedRemovals=removed.Count;
                RelinkedAdditions=sections.Count;
                LocalChanges+=removed.Count+sections.Count+RelinkedPorts;
                SectionsRemoved+=removed.Count;
                SectionsAdded+=sections.Count;
                if(refusal!=null && removed.Count+sections.Count+RelinkedWires+RelinkedPorts!=0) InvalidateMixed();
                EditFallback=null;
                return true;
            }
            finally
            {
                foreach(var (_,section) in sections) section.Dispose();
            }

            bool ApplyGeneral()
            {
                if(snapshot) DropSharedSchedule();
                foreach(var (_,section) in sections) IncludeCallbacks(section);
                if(!snapshot && (order!=null || sections.Any(s=>s.section.order!=null))) InvalidateOrder();
                var writers=new HashSet<Op>();
                var changedInputs=new HashSet<SimPin>();
                var samples=new Dictionary<SimPin,uint>();
                HashSet<SimPin> conflictDrivers=null;
                void Track(SimChip owner,WireDescription wire)
                {
                    var source=owner.GetSimPinFromAddress(wire.SourcePinAddress);
                    var target=owner.GetSimPinFromAddress(wire.TargetPinAddress);
                    changedInputs.Add(target);
                    if(target.numInputConnections>1) target.CollectSources(conflictDrivers??=new HashSet<SimPin>());
                    // A boundary ending at the external outputs cannot
                    // change an edge between two execution stages.
                    if(code[target.Consumer].Boundary &&
                       target.ConnectedTargetPins.All(p=>p.parentChip==root && !p.isInput)) return;
                    var producer=code[source.parentChip.Entry];
                    if(producer.Boundary) writers.UnionWith(Writers(producer,source));
                    else writers.Add(producer);
                }
                // Finish inspecting the old graph before removing any route.
                foreach(var (owner,_,_,delta) in instances)
                foreach(var wire in delta.Drop)
                {
                    if(!snapshot) Track(owner,wire);
                    else
                    {
                        var target=owner.GetSimPinFromAddress(wire.TargetPinAddress);
                        if(SnapshotAt(target.Consumer).Stage) samples[target]=target.State;
                    }
                }
                foreach(var (owner,_,_,delta) in instances)
                foreach(var wire in delta.Drop)
                {
                    var from=wire.SourcePinAddress;
                    var to=wire.TargetPinAddress;
                    if(!snapshot) owner.RemoveConnection(from,to);
                    else if(!TryWire(owner,from,to,false)) return Reject("missing nested Snapshot route");
                    RelinkedWires++;
                }
                if(!snapshot && removed.Count!=0)
                {
                    foreach(var op in writers) Graph.Replace(op.GraphId,Destinations(op));
                    writers.Clear();
                    if(!DropOrderedTrees(removed)) return Reject("nested section has residual edges");
                }
                if(snapshot && (removed.Count!=0 || sections.Count!=0))
                {
                    tail??=new SnapshotTail(code.Length+1);
                    tail.Reserve(sections.Sum(s=>s.section.code.Length));
                    int draws=drawTotal;
                    var batch=new List<Op>(removed.Count);
                    foreach(var child in removed) RemoveSnapshotTree(child,batch);
                    if(batch.Count!=0)
                    {
                        FilterRetired(batch);
                        required=recurrent;
                    }
                    if(drawTotal!=draws) snapshotAdvance=new PcgAdvance(drawTotal);
                }
                if(!snapshot && sections.Count!=0) AttachOrderedTrees(sections,writers);

                if(snapshot && (sections.Count!=0 || instances.Any(p=>p.delta.Ports))) EnableHierarchyOrder();
                int inserted=0;
                foreach(var (owner,parent,nextDefinition,delta) in instances)
                {
                    if(delta.Ports)
                    {
                        owner.RebindPorts(nextDefinition.Source,parent);
                        if(snapshot)
                        {
                            // Every affected edge has been detached. Reassign
                            // only the boundary slots of this placement.
                            if(owner==root)
                            {
                                for(int i=0;i<owner.InputPins.Length;i++) owner.InputPins[i].Resolver=int.MinValue+i;
                                for(int i=0;i<owner.OutputPins.Length;i++) owner.OutputPins[i].Resolver=-RootSpan+i;
                            }
                            else
                            {
                                foreach(var pin in owner.InputPins) AppendPin(pin);
                                foreach(var pin in owner.OutputPins) AppendPin(pin);
                            }
                        }
                        var entry=SnapshotAt(owner.Entry);
                        var exit=SnapshotAt(owner.Exit);
                        entry.Read=entry.Write=owner.InputPins;
                        exit.Read=exit.Write=owner.OutputPins;
                        foreach(var pin in owner.InputPins) pin.Consumer=entry.Rank;
                        foreach(var pin in owner.OutputPins) pin.Consumer=exit.Rank;
                        if(owner==root) external=new uint[owner.InputPins.Length];
                        if(snapshot) { MarkSnapshot(entry.Rank); MarkSnapshot(exit.Rank); }
                        RelinkedPorts++;
                    }
                    if(delta.Removed.Count!=0 && nextDefinition.Children.Length==0)
                        owner.RetireChildren();
                    else if(delta.Removed.Count+delta.Inserted.Count!=0)
                    {
                        owner.IndexView();
                        var previous=owner.SubChips;
                        bool batch=delta.Removed.Count+delta.Inserted.Count>1 && owner.BeginChildBatch();
                        foreach(int id in delta.Removed) owner.RemoveSubChip(id);
                        foreach(int i in delta.Inserted) owner.AddSubChip(sections[inserted++].section.root);
                        if(batch) owner.PublishChildBatch();
                        if(delta.Inserted.Count!=0)
                        {
                            // An ID replacement takes its predecessor's place.
                            // Preserve SimpleDLS tie breaks. Snapshot follows
                            // definition traversal for conflict draw order.
                            int index=0;
                            if(owner==root && dependencies!=null)
                            {
                                // Every folded replacement keeps its placement
                                // and conflict order, including on Snapshot.
                                foreach(var child in previous)
                                {
                                    var live=owner.GetSubChipFromID(child.ID);
                                    live.CreationIndex=child.CreationIndex;
                                    owner.SubChips[index++]=live;
                                }
                                owner.Template=null;
                                continue;
                            }
                            if(!snapshot)
                                foreach(var child in previous)
                                    if(owner.TryGetSubChipFromID(child.ID).chip is { } live)
                                        owner.SubChips[index++]=live;
                            int ordinal=0;
                            foreach(var placement in nextDefinition.Placements)
                            {
                                var child=owner.GetSubChipFromID(placement.id);
                                EditTransaction.Current?.Save(child);
                                child.CreationIndex=ordinal++;
                                if(snapshot || delta.NewIds.Contains(child.ID))
                                    owner.SubChips[index++]=child;
                            }
                        }
                    }
                    owner.Template=owner==root && dependencies!=null ? null : nextDefinition;
                }
                if(snapshot && sections.Count!=0)
                {
                    // Parents and creation indices are final before assigning
                    // the PCG order of an inserted section.
                    int draws=drawTotal;
                    foreach(var (_,section) in sections) InsertSnapshotTree(section);
                    if(callbackCount>1 && sections.Any(s=>!s.section.noCallbacks)) OrderCallbackStages();
                    if(drawTotal!=draws) snapshotAdvance=new PcgAdvance(drawTotal);
                }
                foreach(var (owner,_,_,delta) in instances)
                foreach(var wire in delta.Add)
                {
                    var from=wire.SourcePinAddress;
                    var to=wire.TargetPinAddress;
                    if(!snapshot)
                    {
                        owner.AddConnection(from,to);
                        if(from.PinOwnerID==to.PinOwnerID) InvalidateOrder();
                    }
                    else if(!TryWire(owner,from,to,true)) return Reject("invalid nested Snapshot route");
                    RelinkedWires++;
                }
                if(dependencies!=null) instances[0].delta.RestoreFanouts();
                foreach(var sample in samples)
                    if(sample.Key.numInputConnections!=0) sample.Key.State=sample.Value;
                if(!snapshot)
                {
                    // Follow the final graph too, including any new boundary paths.
                    foreach(var (owner,_,_,delta) in instances)
                    foreach(var wire in delta.Add) Track(owner,wire);
                    foreach(var pin in changedInputs)
                        if(pin.numInputConnections==0) pin.Reset(false);
                    foreach(var op in writers) Graph.Replace(op.GraphId,Destinations(op));
                    if(changedInputs.Count!=0) aliases.RemoveAll(pair=>changedInputs.Contains(pair.input));
                    if(conflictDrivers!=null) RefreshConflictDrivers(conflictDrivers);
                    Components=Graph.Count;
                    ResetStableWires();
                    LocalChanges+=RelinkedWires;
                }
                return true;
            }
        }

        // Keep all existing ranks until the ordered pass. Reserve and update
        // the clock, pulse and key lists once per transaction.
        void AttachOrderedTrees(List<(SimChip owner,EventPlan section)> additions,HashSet<Op> writers)
        {
            int insert=additions.Sum(s=>s.section.code.Length);
            int count=checked(codeCount+insert);
            int at=root.Exit;
            GrowRanks(count);
            if(count>current.Layout.Count) GrowOrderedQueues(count);
            if(!rebuildOrder) MoveOrderedWork(at,count-1);
            code[count-1]=code[at];
#if SIM_TEST || UNITY_EDITOR
            OrderedMoves++;
#endif
            foreach(var (_,section) in additions)
            {
                foreach(var op in section.code)
                {
                    op.GraphId=Graph.AddVertex();
                    code[at]=op;
                    SetRank(op,at);
                    if(op.ExitBoundary) op.Chip.Exit=at;
                    else op.Chip.Entry=at;
                    if(!op.Boundary) writers.Add(op);
                    at++;
                }
                native.AddRange(section.native);
                section.native.Clear();
            }
            UpdateSectionLists(code,root.Exit,insert,true);
            root.Exit=count-1;
            SetRank(code[root.Exit],root.Exit);
            codeCount=count;
            if(rebuildOrder) PrepareOrderedQueues(count,false,0,true);
            scattered=true;
            reindexChildren=true;
        }

        // Ranks may be scattered across pages until the next ordered tick.
        // A second edit can retire any ancestor before that tick.
        bool scattered;

        void MoveOrderedWork(int from,int to)
        {
            RememberWork(code[from]);
            if(current.Unmark(from)) current.Mark(to);
            if(next.Unmark(from)) next.Mark(to);
            calendar.RemoveAndMoveLast(to,from);
        }

        bool DropOrderedTrees(List<SimChip> removed)
        {
            var retired=new HashSet<int>(removed.Count);
            var dropped=new List<Op>(removed.Count);
            void Collect(SimChip child)
            {
                var op=code[child.Entry];
                retired.Add(op.GraphId);
                dropped.Add(op);
                if(!op.Boundary) return;
                foreach(var sub in child.SubChips) Collect(sub);
                var exit=code[child.Exit];
                retired.Add(exit.GraphId);
                dropped.Add(exit);
            }
            foreach(var child in removed) Collect(child);
            if(!Graph.RemoveDetached(retired)) return false;
            aliases.RemoveAll(p=>retired.Contains(code[p.source.parentChip.Entry].GraphId) ||
                                 retired.Contains(code[p.input.parentChip.Entry].GraphId));
            visible.Clear();
            FilterRetired(dropped);
            foreach(var op in dropped)
            {
                RetireCallback(op);
                if(op.Native!=null)
                {
                    native.Remove(op.Native);
                    op.Native.Dispose();
                }
            }
            int count=codeCount-dropped.Count;
            if(!rebuildOrder)
                foreach(var op in dropped)
                {
                    RememberWork(op);
                    current.Unmark(op.Rank);
                    next.Unmark(op.Rank);
                    calendar.Schedule(op.TimerId,-1);
                }
            void Move(int from,int to)
            {
                if(!rebuildOrder) MoveOrderedWork(from,to);
                var op=code[to]=code[from];
                SetRank(op,to);
                if(op.ExitBoundary) op.Chip.Exit=to;
                else op.Chip.Entry=to;
#if SIM_TEST || UNITY_EDITOR
                OrderedMoves++;
#endif
            }
            int last=codeCount-2;
            foreach(var op in dropped)
            {
                if(op.Rank>=count-1) continue;
                while(code[last].Retired) last--;
                Move(last--,op.Rank);
            }
            Move(codeCount-1,count-1);
            code.Clear(count,dropped.Count);
            codeCount=count;
            if(rebuildOrder) PrepareOrderedQueues(count,false,0,false);
            scattered=true;
            reindexChildren=true;
            return true;
        }

        void FilterRetired(List<Op> dropped)
        {
            HashSet<Region> removedRegions=null;
            foreach(var op in dropped)
            {
                op.Retired=true;
                if(op.Region!=null) (removedRegions??=new HashSet<Region>()).Add(op.Region);
            }
            if(removedRegions!=null) regions=Array.FindAll(regions,r=>!removedRegions.Contains(r));
            static void Filter(ref Op[] list)
            {
                if(Array.Exists(list,op=>op.Retired)) list=Array.FindAll(list,op=>!op.Retired);
            }
            Filter(ref keys);
            Filter(ref pulses);
            Filter(ref clocks);
            Filter(ref recurrent);
        }

        void RefreshConflictDrivers(HashSet<SimPin> sources)
        {
#if SIM_TEST || UNITY_EDITOR
            if(ProfileDrivers)
            {
                long start=System.Diagnostics.Stopwatch.GetTimestamp();
                RefreshDriversCore(sources);
                DriverRefresh+=System.Diagnostics.Stopwatch.GetTimestamp()-start;
                return;
            }
#endif
            RefreshDriversCore(sources);
        }

        void RefreshDriversCore(HashSet<SimPin> sources)
        {
            var changed=new HashSet<Op>();
            foreach(var pin in sources)
            {
                bool conflict=pin.ConnectedTargetPins.Any(t=>t.numInputConnections>1);
                if(conflict==pin.DrivesConflict) continue;
                pin.DrivesConflict=conflict;
                var owner=pin.parentChip;
                for(;owner!=null && !owner.Retired;owner=owner.Parent) { }
                if(owner==null) changed.Add(SourceOperation(pin));
            }
            if(changed.Count==0) return;
            var active=new HashSet<Op>(recurrent);
            foreach(var op in changed)
                if(op.RequiresTick || op.Write.Any(p=>p.DrivesConflict)) active.Add(op);
                else active.Remove(op);
            recurrent=active.ToArray();
        }
    }
}
