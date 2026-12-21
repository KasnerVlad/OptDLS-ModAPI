using System;
using System.Collections.Generic;
using System.Linq;
using DLS.Description;

namespace DLS.Simulation
{
    internal sealed partial class EventPlan
    {
        internal static bool RelinkDefinitions=Array.IndexOf(Environment.GetCommandLineArgs(),"-rebuildDefinitions")<0;
        internal int RelinkedWires, RelinkedRemovals, RelinkedInstances, RelinkedDefinitions;

        // Resolve a definition pair once. The same difference applies at
        // every placement, even when SimpleDLS has permuted its children.
        sealed class DefinitionDelta
        {
            internal readonly List<(int id,Definition next)> Changed=new();
            internal readonly List<int> Removed=new();
            internal readonly List<WireDescription> Drop=new(), Add=new();

            internal bool Compare(Definition before,Definition after)
            {
                var a=before.Source;
                var b=after.Source;
                static bool SamePins(PinDescription[] x,PinDescription[] y)
                {
                    if(x.Length!=y.Length) return false;
                    for(int i=0;i<x.Length;i++)
                        if(x[i].ID!=y[i].ID || x[i].BitCount!=y[i].BitCount) return false;
                    return true;
                }
                if(a.SubChips.Length!=before.Children.Length || before.Routes==null ||
                   a.ChipType!=ChipType.Custom || b.ChipType!=ChipType.Custom ||
                   !ChipDescription.NameMatch(a.Name,b.Name) || !SamePins(a.InputPins,b.InputPins) ||
                   !SamePins(a.OutputPins,b.OutputPins)) return false;
                int j=0;
                for(int i=0;i<a.SubChips.Length;i++)
                {
                    var sub=a.SubChips[i];
                    if(j==b.SubChips.Length || b.SubChips[j].ID!=sub.ID)
                    {
                        Removed.Add(sub.ID);
                        continue;
                    }
                    var other=b.SubChips[j];
                    if(!ChipDescription.NameMatch(sub.Name,other.Name) ||
                       !sub.InternalData.AsSpan().SequenceEqual(other.InternalData)) return false;
                    if(before.Children[i].Hash!=after.Children[j].Hash)
                        Changed.Add((sub.ID,after.Children[j]));
                    j++;
                }
                if(j!=b.SubChips.Length) return false;

                // Multiple copies of an edge are separate PCG inputs.
                // Retain an unchanged prefix of each fan-out in wire order.
                // Description objects can be edited and saved in place.
                // Read the old endpoints from the compiled binding layout.
                int boundary=a.InputPins.Length+a.OutputPins.Length;
                PinAddress Address(int index)
                {
                    var pin=before.Ports[index];
                    return new PinAddress(pin[0],index<boundary ? 0 : pin[1]);
                }
                var old=before.Routes.Select(pair=>new WireDescription {
                    SourcePinAddress=Address(pair[0]),TargetPinAddress=Address(pair[1])
                }).ToLookup(w=>w.SourcePinAddress,w=>w);
                var revised=b.Wires.ToLookup(w=>w.SourcePinAddress,w=>w);
                foreach(var source in old.Select(g=>g.Key).Union(revised.Select(g=>g.Key)))
                {
                    var left=old[source].ToArray();
                    var right=revised[source].ToArray();
                    int k=0;
                    while(k<left.Length && k<right.Length &&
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

        internal bool TryRelink(Definition updated)
        {
            RelinkedWires=RelinkedRemovals=RelinkedInstances=RelinkedDefinitions=0;
            bool Reject(string reason) { EditFallback=reason; return false; }
            if(!LocalEnabled || !RelinkDefinitions || !noCallbacks || order!=null || single!=null ||
               (snapshot ? !splitResolvers || commitCount!=0 : Graph==null))
                return Reject("definition requires an expanded editable plan");
            var differences=new Dictionary<(Definition,Definition),DefinitionDelta>();
            var instances=new List<(SimChip owner,Definition next,DefinitionDelta delta)>();
            var removed=new List<SimChip>();
            bool Inspect(SimChip owner,Definition nextDefinition)
            {
                var previous=owner.Template;
                if(previous==null || owner.ImageView || owner.Closed || owner.Region!=null ||
                   SnapshotAt(owner.Entry) is not { Boundary:true } entry || entry.Chip!=owner) return false;
                if(!differences.TryGetValue((previous,nextDefinition),out var delta))
                {
                    delta=new DefinitionDelta();
                    if(!delta.Compare(previous,nextDefinition)) return false;
                    differences.Add((previous,nextDefinition),delta);
                }
                instances.Add((owner,nextDefinition,delta));
                foreach(var (id,childDefinition) in delta.Changed)
                {
                    var child=owner.TryGetSubChipFromID(id).chip;
                    if(child==null || !Inspect(child,childDefinition)) return false;
                }
                foreach(int id in delta.Removed)
                {
                    var child=owner.TryGetSubChipFromID(id).chip;
                    if(child==null || SnapshotAt(child.Entry)?.Chip!=child) return false;
                    removed.Add(child);
                }
                foreach(var wire in delta.Add)
                {
                    var from=owner.GetSimPinFromAddress(wire.SourcePinAddress);
                    var to=owner.GetSimPinFromAddress(wire.TargetPinAddress);
                    if(snapshot)
                    {
                        var writer=SnapshotAt(SnapshotSourceRank(from));
                        if(!writer.Stage && !SnapshotAt(to.Consumer).Stage && writer.Rank>=to.Consumer) return false;
                    }
                    else if(from.parentChip==to.parentChip && from.parentChip!=owner) return false;
                }
                return true;
            }
            if(!Inspect(root,updated)) return Reject("definition layout, ordering or execution boundary changed");

            // No hierarchy or live wire changes until every placement has
            // passed inspection. Collect upstream producers on the old graph.
            var writers=new HashSet<Op>();
            var changedInputs=new HashSet<SimPin>();
            var samples=new Dictionary<SimPin,uint>();
            bool refreshConflicts=false;
            if(snapshot)
            {
                // A stage reads its previous sample before the next producer
                // commit. A temporary zero-driver state inside the transaction
                // must not turn this sample into a disconnected input.
                foreach(var (owner,_,delta) in instances)
                foreach(var wire in delta.Add)
                {
                    var pin=owner.GetSimPinFromAddress(wire.TargetPinAddress);
                    if(pin.numInputConnections!=0 && SnapshotAt(pin.Consumer).Stage) samples[pin]=pin.State;
                }
            }
            else
            {
                foreach(var (owner,_,delta) in instances)
                foreach(var wire in delta.Drop.Concat(delta.Add))
                {
                    var source=owner.GetSimPinFromAddress(wire.SourcePinAddress);
                    var producer=code[source.parentChip.Entry];
                    if(producer.Boundary) writers.UnionWith(Writers(producer,source));
                    else writers.Add(producer);
                    var target=owner.GetSimPinFromAddress(wire.TargetPinAddress);
                    changedInputs.Add(target);
                    refreshConflicts|=target.numInputConnections>1;
                }
            }
            foreach(bool adding in new[]{false,true})
            foreach(var (owner,_,delta) in instances)
            foreach(var wire in adding ? delta.Add : delta.Drop)
            {
                var from=wire.SourcePinAddress;
                var to=wire.TargetPinAddress;
                if(snapshot)
                {
                    if(!TryWire(owner,from,to,adding)) return Reject("invalid nested Snapshot route");
                }
                else if(adding) owner.AddConnection(from,to);
                else owner.RemoveConnection(from,to);
                RelinkedWires++;
            }
            foreach(var sample in samples) sample.Key.State=sample.Value;
            if(!snapshot)
            {
                // A permanently disconnected pin has no last delivery in
                // the new definition. Keep history on a replaced driver.
                foreach(var pin in changedInputs)
                    if(pin.numInputConnections==0) pin.Reset(false);
                foreach(var op in writers) Graph.Replace(op.GraphId,Destinations(op));
                if(changedInputs.Count!=0) aliases.RemoveAll(pair=>changedInputs.Contains(pair.input));
                refreshConflicts|=changedInputs.Any(pin=>pin.numInputConnections>1);
                if(removed.Count!=0 && !DropOrderedTrees(removed)) return Reject("nested section has residual edges");
                if(refreshConflicts) RefreshConflictDrivers();
                Components=Graph.Count;
                upstream=null;
                ResetStableWires();
                LocalChanges+=RelinkedWires;
            }
            else if(removed.Count!=0)
            {
                if(tail==null)
                {
                    tail=new SnapshotTail(code.Length+1);
                    tail.Reserve(0);
                }
                int draws=drawTotal;
                var batch=new List<Op>(removed.Count);
                foreach(var child in removed) RemoveSnapshotTree(child,batch);
                // A shared clock may have thousands of placements. Filter
                // each base schedule once, after retiring individual marks.
                if(batch.Count!=0)
                {
                    UpdateSectionLists(batch.ToArray(),0,batch.Count,false);
                    required=recurrent;
                }
                if(drawTotal!=draws) snapshotAdvance=new PcgAdvance(drawTotal);
            }
            foreach(var (owner,nextDefinition,delta) in instances)
            {
                if(delta.Removed.Count!=0)
                {
                    bool batch=delta.Removed.Count>1 && owner.BeginChildBatch();
                    foreach(int id in delta.Removed) owner.RemoveSubChip(id);
                    if(batch) owner.PublishChildBatch();
                }
                owner.Template=nextDefinition;
            }
            RelinkedDefinitions=differences.Count;
            RelinkedInstances=instances.Count;
            RelinkedRemovals=removed.Count;
            LocalChanges+=removed.Count;
            SectionsRemoved+=removed.Count;
            if(removed.Count!=0 || RelinkedWires!=0) Mixed=null;
            EditFallback=null;
            return true;
        }

        // Remove the disjoint ranges in a single compaction. Removing one
        // instance at a time would shift the same suffix thousands of times.
        bool DropOrderedTrees(List<SimChip> removed)
        {
            var retired=new HashSet<Op>();
            var empty=new List<int>();
            foreach(var child in removed)
            {
                int end=code[child.Entry].Boundary ? child.Exit : child.Entry;
                for(int i=child.Entry;i<=end;i++)
                {
                    var op=code[i];
                    retired.Add(op);
                    if(!op.Boundary) Graph.Replace(op.GraphId,empty);
                }
            }
            foreach(var op in retired)
                if(!Graph.RemoveVertex(op.GraphId)) return false;
            aliases.RemoveAll(p=>retired.Contains(code[p.source.parentChip.Entry]) ||
                                 retired.Contains(code[p.input.parentChip.Entry]));
            visible.Clear();
            var dropped=retired.ToArray();
            UpdateSectionLists(dropped,0,dropped.Length,false);
            foreach(var op in dropped)
                if(op.Native!=null)
                {
                    native.Remove(op.Native);
                    op.Native.Dispose();
                }
            int count=0;
            foreach(var op in ActiveCode)
            {
                if(retired.Contains(op)) continue;
                code[count]=op;
                SetRank(op,count);
                if(op.ExitBoundary) op.Chip.Exit=count;
                else op.Chip.Entry=count;
                count++;
            }
            Array.Clear(code,count,codeCount-count);
            if(spareHasReferences) Array.Clear(spare,0,codeCount);
            spareHasReferences=false;
            codeCount=count;
            PrepareOrderedQueues(count,false,0,false);
            reindexChildren=true;
            return true;
        }

        void RefreshConflictDrivers()
        {
            foreach(var op in ActiveCode)
                foreach(var pin in op.Write)
                    pin.DrivesConflict=pin.ConnectedTargetPins.Any(t=>t.numInputConnections>1);
            recurrent=ActiveCode.Where(o=>o.RequiresTick || o.Write.Any(p=>p.DrivesConflict)).ToArray();
        }
    }
}
