using System;
using System.Collections.Generic;
using System.Linq;
using DLS.Description;

namespace DLS.Simulation
{
    // Stable graph IDs survive SimpleDLS execution-rank permutations. Parallel
    // wires have independent entries; deleting one must not delete the other.
    internal sealed class EditableGraph
    {
        // Shared across openings. Build the reverse index once, before the
        // plan is published. Preserve duplicate edges in both directions.
        internal sealed class Image
        {
            internal readonly List<int>[] Forward;
            internal readonly int[] Component, Offsets, Reverse;
            internal readonly int Count;

            internal Image(List<int>[] edges,int[] components,int count,Action checkpoint=null)
            {
                Forward=edges;
                Component=components;
                Count=count;
                Offsets=new int[edges.Length+1];
                for(int i=0;i<edges.Length;i++)
                {
                    if((i&4095)==0) checkpoint?.Invoke();
                    foreach(int target in edges[i]) Offsets[target]++;
                }
                int size=0;
                for(int i=0;i<edges.Length;i++) Offsets[i]=size=checked(size+Offsets[i]);
                Offsets[edges.Length]=size;
                Reverse=new int[size];
                // End cursors become start offsets. No temporary cursor array.
                for(int i=edges.Length-1;i>=0;i--)
                {
                    if((i&4095)==0) checkpoint?.Invoke();
                    foreach(int target in edges[i]) Reverse[--Offsets[target]]=i;
                }
            }
        }

        readonly Image image;
        readonly Dictionary<int,List<int>> forward=new(), reverse=new();
        readonly Dictionary<int,int> component=new();
        readonly Stack<int> vacant=new();
        int highWater;
        internal int Visited, Changed, Count;
        internal int PrivateRows => forward.Count+reverse.Count;
        internal int PrivateLabels => component.Count;

        internal EditableGraph(Image image)
        {
            this.image=image;
            Count=image.Count;
            highWater=image.Forward.Length;
        }

        List<int> Targets(int id) => forward.TryGetValue(id,out var row) ? row :
            id<image.Forward.Length ? image.Forward[id] : null;

        List<int> Writable(int id,bool incoming)
        {
            var rows=incoming ? reverse : forward;
            if(rows.TryGetValue(id,out var row)) return row;
            if(id>=image.Forward.Length) row=new List<int>();
            else if(!incoming) row=new List<int>(image.Forward[id]);
            else
            {
                int start=image.Offsets[id], end=image.Offsets[id+1];
                row=new List<int>(end-start);
                for(int i=start;i<end;i++) row.Add(image.Reverse[i]);
            }
            rows.Add(id,row);
            return row;
        }

        HashSet<int> Visit(int start,bool incoming=false,HashSet<int> limit=null,int group=-1)
        {
            var seen=new HashSet<int>{start};
            var todo=new Stack<int>();
            todo.Push(start);
            void Push(int j)
            {
                if((limit==null || limit.Contains(j)) && (group<0 || ComponentOf(j)==group) &&
                    seen.Add(j)) todo.Push(j);
            }
            while(todo.Count!=0)
            {
                int i=todo.Pop();
                Visited++;
                if(!incoming)
                {
                    var targets=Targets(i);
                    if(targets!=null) foreach(int j in targets) Push(j);
                }
                else if(reverse.TryGetValue(i,out var sources))
                {
                    foreach(int j in sources) Push(j);
                }
                else if(i<image.Forward.Length)
                    for(int k=image.Offsets[i];k<image.Offsets[i+1];k++) Push(image.Reverse[k]);
            }
            return seen;
        }
        internal void Replace(int source,List<int> targets)
        {
            // Keep multiplicities when two nested paths reach the same stage.
            var delta=new Dictionary<int,int>();
            var original=Targets(source);
            if(original!=null) foreach(int i in original) delta[i]=delta.GetValueOrDefault(i)-1;
            foreach(int i in targets) delta[i]=delta.GetValueOrDefault(i)+1;
            foreach(var pair in delta)
                for(int n=0;n<Math.Abs(pair.Value);n++) Edit(source,pair.Key,pair.Value>0);
        }

        int InitialLabel(int id) => id<image.Component.Length ? image.Component[id] : id;
        internal int ComponentOf(int id) => component.TryGetValue(id,out int c) ? c : InitialLabel(id);

        void Relabel(int id,int label)
        {
            if(label==InitialLabel(id)) component.Remove(id);
            else component[id]=label;
        }

        internal int AddVertex()
        {
            Count++;
            return vacant.Count!=0 ? vacant.Pop() : highWater++;
        }

        internal bool RemoveVertex(int id)
        {
            if(Targets(id)?.Count>0 || ComponentOf(id)!=id) return false;
            if(reverse.TryGetValue(id,out var row) ? row.Count!=0 :
               id<image.Forward.Length && image.Offsets[id]!=image.Offsets[id+1]) return false;
            // An empty override must survive slot reuse if the image had edges.
            if(id>=image.Forward.Length)
            {
                forward.Remove(id);
                reverse.Remove(id);
            }
            vacant.Push(id);
            Count--;
            return true;
        }

        internal void Edit(int a,int b,bool adding)
        {
            Visited=Changed=0;
            int ca=ComponentOf(a), cb=ComponentOf(b);
            var outputs=Writable(a,false);
            var inputs=Writable(b,true);
            if(adding)
            {
                outputs.Add(b);
                inputs.Add(a);
                if(ca==cb) return;
                var possible=Visit(b);
                if(!possible.Contains(a)) return;
                var merged=Visit(a,true,possible);
                var replaced=new HashSet<int>();
                foreach(int i in merged) replaced.Add(ComponentOf(i));
                Count-=replaced.Count-1;
                foreach(int i in merged) Relabel(i,ca);
                Changed=merged.Count;
            }
            else
            {
                if(!outputs.Remove(b) || !inputs.Remove(a))
                    throw new InvalidOperationException("Missing graph edge");
                if(ca!=cb || a==b) return;
                if(Visit(a,group:ca).Contains(b)) return;
                // Any simple path from b in the old SCC avoids a->b.
                // Thus b still reaches every member after removing that edge.
                int[] ids=Visit(b,group:ca).ToArray();
                var local=new Dictionary<int,int>();
                for(int i=0;i<ids.Length;i++) local.Add(ids[i],i);
                var edges=new List<int>[ids.Length];
                for(int i=0;i<ids.Length;i++)
                {
                    edges[i]=new List<int>();
                    foreach(int dest in Targets(ids[i]))
                        if(local.TryGetValue(dest,out var to)) edges[i].Add(to);
                }
                var split=DefinitionCompiler.Components(edges);
                Count--;
                for(int i=0;i<ids.Length;i++)
                {
                    Relabel(ids[i],ids[split[i]]);
                    if(split[i]==i) Count++;
                }
                Changed=ids.Length;
            }
        }
    }

    internal sealed partial class EventPlan
    {
        internal EditableGraph Graph;
        internal int LocalChanges;
        internal string EditFallback;
        internal static bool LocalEnabled=true;
        bool reindexChildren;

        // Edits arrive at the simulation boundary. A child is attached before
        // its wires, and detached after them. Compile only its own operations.
        // The mandatory ordered tick reconstructs the two rank queues and
        // reschedules timers from retained chip state, just as for a fresh plan.
        internal int SectionsAdded, SectionsRemoved, LastReused;
        internal bool TrySection(SimChip owner,SimChip added,int removed)
        {
            if(snapshot) return TrySnapshotSection(owner,added,removed);
            if(!LocalEnabled || owner!=root || Graph==null || order!=null ||
               !noCallbacks || single!=null || !code[0].Boundary || root.Exit!=code.Length-1) return false;
            var child=added ?? root.TryGetSubChipFromID(removed).chip;
            if(child==null || child.InputPins.Any(p=>p.numInputConnections!=0) ||
               child.OutputPins.Any(p=>p.ConnectedTargetPins.Length!=0)) return false;

            using var section=added==null ? null : new EventPlan(child,false,section:true);
            if(section!=null && (section.order!=null ||
               section.code.Any(o=>o.Chip.Template?.Extension!=null))) return false;
            int at=added==null ? child.Entry : root.Exit;
            if(added==null && ((uint)at>=code.Length || code[at].Chip!=child)) return false;
            int drop=added!=null ? 0 : code[at].Boundary ? child.Exit-at+1 : 1;
            int insert=section?.code.Length??0;
            int count=code.Length-drop+insert;
            var revised=new Op[count];
            Array.Copy(code,revised,at);
            Array.Copy(code,at+drop,revised,at+insert,code.Length-at-drop);
            LastReused=code.Length-drop;
            if(added!=null)
            {
                foreach(var op in section.code) op.GraphId=Graph.AddVertex();
                section.code.CopyTo(revised,at);
                native.AddRange(section.native);
                section.native.Clear();
                root.AddSubChip(added);
                SectionsAdded++;
            }
            else
            {
                // Clear the internal edges before releasing IDs, including
                // both directions of feedback and duplicate connections.
                var empty=new List<int>();
                for(int i=at;i<at+drop;i++)
                    if(!code[i].Boundary) Graph.Replace(code[i].GraphId,empty);
                for(int i=at;i<at+drop;i++)
                {
                    if(Graph.RemoveVertex(code[i].GraphId)) continue;
                    // Invalid reverse index. The owner still has the original
                    // hierarchy and resources and can safely rebuild the plan.
                    EditFallback="detached section has residual edges";
                    return false;
                }
                for(int i=at;i<at+drop;i++)
                {
                    var op=code[i];
                    if(op.Native!=null)
                    {
                        native.Remove(op.Native);
                        op.Native.Dispose();
                    }
                }
                visible.Clear();
                aliases.RemoveAll(x=>x.source.parentChip.Entry>=at && x.source.parentChip.Entry<at+drop ||
                    x.input.parentChip.Entry>=at && x.input.parentChip.Entry<at+drop);
                root.RemoveSubChip(removed);
                SectionsRemoved++;
            }
            code=revised;
            spare=new Op[count];
            for(int i=at;i<count;i++)
            {
                var op=code[i];
                bool exit=op.Boundary && op.Rank==op.Chip.Exit;
                SetRank(op,i);
                if(exit) op.Chip.Exit=i;
                else op.Chip.Entry=i;
            }
            if(added!=null)
                for(int i=at;i<at+insert;i++)
                    if(!code[i].Boundary) Graph.Replace(code[i].GraphId,Destinations(code[i]));
            regions=code.Where(o=>o.Region!=null).Select(o=>o.Region).ToArray();
            keys=code.Where(o=>o.Chip.ChipType==ChipType.Key).ToArray();
            pulses=code.Where(o=>o.Chip.ChipType==ChipType.Pulse).ToArray();
            clocks=code.Where(o=>o.Chip.ChipType==ChipType.Clock).ToArray();
            recurrent=code.Where(o=>o.RequiresTick || o.Write.Any(p=>p.DrivesConflict)).ToArray();
            current.Dispose();
            next.Dispose();
            calendar.Dispose();
            var layout=new DLS.Kernel.Tree64Layout(count);
            current=new DLS.Kernel.Tree64(layout);
            next=new DLS.Kernel.Tree64(layout);
            calendar=new DLS.Kernel.Calendar(count);
            Components=Graph.Count;
            upstream=null;
            Mixed=null;
            reindexChildren=true;
            LocalChanges++;
            EditFallback=null;
            return true;
        }
        // A disconnected subtree can be compiled independently in Snapshot.
        // Keep the route and stage partitions distinct and carry outstanding
        // work by operation identity, even when the same editor ID is reused.
        // Splice a rank and retain pending work, including both tick phases
        // and timer deadlines. A new operation has no corresponding old slot.
        void ReplaceSnapshotRanks(Op[] replacement)
        {
            var layout=new DLS.Kernel.Tree64Layout(replacement.Length);
            var live=new DLS.Kernel.Tree64(layout);
            DLS.Kernel.Tree64 later=null;
            DLS.Kernel.Calendar timers=null;
            try
            {
                later=new DLS.Kernel.Tree64(layout);
                timers=new DLS.Kernel.Calendar(replacement.Length);
                for(int i=0;i<replacement.Length;i++)
                {
                    var op=replacement[i];
                    if((uint)op.Rank>=code.Length || code[op.Rank]!=op) { live.Mark(i); continue; }
                    if(current.Contains(op.Rank)) live.Mark(i);
                    if(next.Contains(op.Rank)) later.Mark(i);
                    long due=calendar.Deadline(op.TimerId);
                    if(due>=0) timers.Schedule(i,due);
                }
            }
            catch { live.Dispose(); later?.Dispose(); timers?.Dispose(); throw; }
            current.Dispose();
            next.Dispose();
            calendar.Dispose();
            current=live;
            next=later;
            calendar=timers;
            code=replacement;
            buffer=new Op[code.Length];
            for(int i=0;i<code.Length;i++)
            {
                var op=code[i];
                SetRank(op,i);
                if(op.Resolve==null) IndexSnapshotWriter(op);
            }
        }

        bool TrySnapshotSection(SimChip owner,SimChip added,int removed)
        {
            if(!LocalEnabled || owner!=root || single!=null || !noCallbacks || conflicts.Count!=0 ||
               commitCount!=0 || !code.Any(op=>op.Chip==root && op.Boundary)) return false;
            var child=added ?? root.TryGetSubChipFromID(removed).chip;
            if(child==null || child.InputPins.Any(p=>p.numInputConnections!=0) ||
               child.OutputPins.Any(p=>p.ConnectedTargetPins.Length!=0)) return false;
            using var section=added==null ? null : new EventPlan(child,true,section:true);
            if(section!=null && (section.conflicts.Count!=0 ||
                section.code.Any(o=>o.Chip.Template?.Extension!=null))) return false;
            var removedNodes=new HashSet<SimChip>();
            void Collect(SimChip node)
            {
                removedNodes.Add(node);
                foreach(var sub in node.SubChips) Collect(sub);
            }
            if(added==null) Collect(child);
            var retained=code.Where(o=>!removedNodes.Contains(o.Chip)).ToArray();
            var extra=section?.code ?? Array.Empty<Op>();
            var replacement=retained.Where(o=>!o.Stage).Concat(extra.Where(o=>!o.Stage))
                .Concat(retained.Where(o=>o.Stage)).Concat(extra.Where(o=>o.Stage)).ToArray();
            if(section!=null)
            {
                foreach(var op in extra)
                    if(!op.Boundary || op.Write==op.Chip.InputPins) op.Chip.SnapshotOrdinal+=snapshotOrdinal;
                snapshotOrdinal+=section.snapshotOrdinal;
            }
            ReplaceSnapshotRanks(replacement);
            if(added!=null) { root.AddSubChip(child); SectionsAdded++; }
            else { root.RemoveSubChip(removed); SectionsRemoved++; }
            LastReused=retained.Length;
            regions=code.Where(o=>o.Region!=null).Select(o=>o.Region).ToArray();
            keys=code.Where(o=>o.Chip.ChipType==ChipType.Key).ToArray();
            pulses=code.Where(o=>o.Chip.ChipType==ChipType.Pulse).ToArray();
            clocks=code.Where(o=>o.Chip.ChipType==ChipType.Clock).ToArray();
            required=recurrent=code.Where(o=>o.RequiresTick).ToArray();
            Mixed=null;
            LocalChanges++;
            EditFallback=null;
            return true;
        }

        // Ports on an expanded root retain their two existing boundary ranks.
        // Connected pins must first go through the ordinary wire deletion path.
        internal bool TryPort(SimChip chip,SimPin added,int removed)
        {
            if(!LocalEnabled || chip!=root || single!=null || OrderedExtension || order!=null ||
               code.Length<2 || ReferenceEquals(root.InputPins,root.OutputPins)) return false;
            var entry=Array.Find(code,o=>o.Chip==root && o.Boundary && o.Write==root.InputPins);
            var exit=Array.Find(code,o=>o.Chip==root && o.Boundary && o.Write==root.OutputPins);
            if(entry==null || exit==null) return false;
            if(added!=null) root.AddPin(added,added.isInput);
            else
            {
                var pin=root.InputPins.Concat(root.OutputPins).FirstOrDefault(p=>p.ID==removed);
                if(pin==null || pin.ConnectedTargetPins.Length!=0 || pin.numInputConnections!=0) return false;
                root.RemovePin(removed);
            }
            entry.Read=entry.Write=root.InputPins;
            exit.Read=exit.Write=root.OutputPins;
            if(added!=null) added.Consumer=added.isInput?entry.Rank:exit.Rank;
            external=new uint[root.InputPins.Length];
            current.Mark(entry.Rank);
            current.Mark(exit.Rank);
            Mixed=null;
            LocalChanges++;
            return true;
        }

        // The reverse index is needed only for structural edits that cross
        // custom-chip boundaries. Ordinary delivery never walks it.
        Dictionary<SimPin,List<(Op writer,SimPin output)>> upstream;
        HashSet<Op> Writers(Op producer,SimPin source)
        {
            var found=new HashSet<Op>();
            if(!producer.Boundary) { found.Add(producer); return found; }
            if(producer.Chip==root) return found;
            if(upstream==null)
            {
                upstream=new Dictionary<SimPin,List<(Op,SimPin)>>();
                foreach(var op in code)
                foreach(var pin in op.Write)
                foreach(var target in pin.ConnectedTargetPins)
                {
                    if(!code[target.Consumer].Boundary) continue;
                    if(!upstream.TryGetValue(target,out var list)) upstream[target]=list=new List<(Op,SimPin)>();
                    list.Add((op,pin));
                }
            }
            var seen=new HashSet<SimPin>();
            var work=new Stack<SimPin>();
            work.Push(source);
            while(work.Count>0)
            {
                var pin=work.Pop();
                if(!seen.Add(pin) || !upstream.TryGetValue(pin,out var producers)) continue;
                foreach(var pair in producers)
                    if(pair.writer.Boundary) work.Push(pair.output);
                    else found.Add(pair.writer);
            }
            return found;
        }

        List<int> Destinations(Op from)
        {
            var targets=new List<int>();
            var seen=new HashSet<SimPin>();
            var work=new Stack<SimPin>();
            foreach(var p in from.Write)
            {
                seen.Clear();
                work.Push(p);
                while(work.Count>0)
                    foreach(var pin in work.Pop().ConnectedTargetPins)
                    {
                        var op=code[pin.Consumer];
                        if(!op.Boundary) targets.Add(op.GraphId);
                        else if(seen.Add(pin)) work.Push(pin);
                    }
            }
            return targets;
        }

        // A single-driver route has exactly one predecessor per input.
        // Store its current rank on the receiving pin, including across
        // hierarchy boundaries. Resolver ranks are owned by the conflict plan.
        static void IndexSnapshotWriter(Op op)
        {
            if(!op.Boundary || op.Write==op.Chip.InputPins) op.Chip.Entry=op.Rank;
            else op.Chip.Exit=op.Rank;
            foreach(var source in op.Write)
            foreach(var dest in source.ConnectedTargetPins)
                if(dest.numInputConnections==1) dest.SnapshotWriter=op.Rank;
        }

        int SnapshotSourceRank(SimPin output)
        {
            var owner=output.parentChip;
            if(owner==root) return output.Consumer;
            int entry=owner.Entry;
            if((uint)entry>=code.Length || code[entry].Chip!=owner) return -1;
            return !output.isInput && code[entry].Boundary ? owner.Exit : entry;
        }

        internal int RouteReorders, LastRouteRanks, LastRouteVisits, ResolverMoves;

        // Insert writer -> reader against the current zero-delay ordering.
        // Only predecessors of writer and successors of reader inside the
        // inverted interval can violate topological order. Keep the other
        // ranks fixed, even when a long unrelated branch lies between them.
        bool ReorderSnapshotRoutes(int writer,int reader)
        {
            if(!noCallbacks || commitCount!=0 || reader==writer) return false;
            var before=new HashSet<int>();
            var after=new HashSet<int>();
            var work=new Stack<int>();
            work.Push(reader);
            while(work.Count>0)
            {
                int rank=work.Pop();
                if(rank==writer) return false; // Ambiguous zero-delay loop.
                if(rank>writer || !after.Add(rank)) continue;
                var op=code[rank];
                LastRouteVisits++;
                if(op.Resolve!=null)
                {
                    if(op.Resolve.Consumer<=writer) work.Push(op.Resolve.Consumer);
                    continue;
                }
                foreach(var source in op.Write)
                foreach(var target in source.ConnectedTargetPins)
                {
                    int nextRank=target.numInputConnections>1 ? target.Resolver : target.Consumer;
                    if(nextRank<=writer) work.Push(nextRank);
                }
            }
            work.Push(writer);
            while(work.Count>0)
            {
                int rank=work.Pop();
                if(after.Contains(rank)) return false;
                if(!before.Add(rank)) continue;
                var op=code[rank];
                LastRouteVisits++;
                foreach(var pin in op.Read)
                {
                    if(op.Resolve==null && pin.numInputConnections==0) continue;
                    int parent=op.Resolve!=null ? SnapshotSourceRank(pin) :
                        pin.numInputConnections>1 ? pin.Resolver : pin.SnapshotWriter;
                    if((uint)parent>=code.Length) return false;
                    if(parent>=reader && !code[parent].Stage) work.Push(parent);
                }
            }

            // Both sets are disjoint. A predecessor cannot move ahead of
            // one of its own inputs and a successor cannot pass a consumer.
            int[] ranks=before.Concat(after).OrderBy(r=>r).ToArray();
            var moved=new (Op op,bool now,bool later)[ranks.Length];
            int lo=0,hi=before.Count;
            foreach(int rank in ranks)
            {
                var op=code[rank];
                if(op.Stage || calendar.Deadline(op.TimerId)>=0) return false;
                moved[before.Contains(rank) ? lo++ : hi++]=(op,current.Contains(rank),next.Contains(rank));
            }
            foreach(int rank in ranks)
            {
                current.Unmark(rank);
                next.Unmark(rank);
            }
            for(int i=0;i<ranks.Length;i++)
            {
                int rank=ranks[i];
                var (op,now,later)=moved[i];
                code[rank]=op;
                // The conflict list and driver order, hence PCG offsets,
                // stay intact. Only the queue position of a resolver moves.
                if(op.Resolve!=null && op.Rank!=rank) ResolverMoves++;
                SetRank(op,rank);
                if(op.Resolve==null) IndexSnapshotWriter(op);
                if(now) current.Mark(rank);
                if(later) next.Mark(rank);
            }
            LastRouteRanks=ranks.Length;
            RouteReorders++;
            return true;
        }

        // Snapshot assigns draws in definition traversal order, independent of
        // topological rank. The same order applies to sources within one net.
        static int CompareSnapshotPins(SimPin a,SimPin b)
        {
            int cmp=a.parentChip.SnapshotOrdinal.CompareTo(b.parentChip.SnapshotOrdinal);
            if(cmp!=0) return cmp;
            if(a.isInput!=b.isInput) return a.isInput ? -1 : 1;
            var pins=a.isInput ? a.parentChip.InputPins : a.parentChip.OutputPins;
            return Array.IndexOf(pins,a).CompareTo(Array.IndexOf(pins,b));
        }

        internal int ResolverAdds, ResolverRemoves, ResolverUpdates;
        internal static bool EditSnapshotBuses=Array.IndexOf(Environment.GetCommandLineArgs(),"-rebuildSnapshotBuses")<0;

        bool EditSnapshotConflict(SimPin input,SimPin output,PinAddress from,PinAddress to,int writer,bool adding)
        {
            if(!EditSnapshotBuses || !noCallbacks || commitCount!=0 || input.Driver!=null) return false;
            int count=input.numInputConnections;
            Op resolver=null;
            var sources=new List<SimPin>(count+1);
            if(count==1)
            {
                if(!adding || (uint)input.SnapshotWriter>=code.Length) return false;
                var old=Array.Find(code[input.SnapshotWriter].Write,p=>Array.IndexOf(p.ConnectedTargetPins,input)>=0);
                if(old==null) return false;
                sources.Add(old);
            }
            else
            {
                if((uint)input.Resolver>=code.Length) return false;
                resolver=code[input.Resolver];
                if(resolver.Resolve!=input || resolver.Read.Length!=count) return false;
                sources.AddRange(resolver.Read);
            }
            if(adding)
            {
                int reader=resolver?.Rank ?? input.Consumer;
                if(!code[reader].Stage && !code[writer].Stage && writer>=reader &&
                   !ReorderSnapshotRoutes(writer,reader)) return false;
                int pos=sources.FindIndex(p=>CompareSnapshotPins(output,p)<0);
                sources.Insert(pos<0 ? sources.Count : pos,output);
            }
            else if(!sources.Remove(output)) return false;

            if(resolver==null)
            {
                // Place before the reader and after all non-stage sources.
                // Stages publish in a separate pass, after all evaluations.
                int rank=input.Consumer;
                if(code[rank].Stage) while(rank>0 && code[rank-1].Stage) rank--;
                resolver=new Op { Rank=-1, Resolve=input, Write=new[]{input} };
                var expanded=new Op[code.Length+1];
                Array.Copy(code,expanded,rank);
                expanded[rank]=resolver;
                Array.Copy(code,rank,expanded,rank+1,code.Length-rank);
                ReplaceSnapshotRanks(expanded);
                int pos=conflicts.FindIndex(o=>CompareSnapshotPins(input,o.Resolve)<0);
                conflicts.Insert(pos<0 ? conflicts.Count : pos,resolver);
                ResolverAdds++;
            }
            else if(sources.Count==1)
            {
                int rank=resolver.Rank;
                var reduced=new Op[code.Length-1];
                Array.Copy(code,reduced,rank);
                Array.Copy(code,rank+1,reduced,rank,reduced.Length-rank);
                ReplaceSnapshotRanks(reduced);
                conflicts.Remove(resolver);
                resolver=null;
                ResolverRemoves++;
            }
            else ResolverUpdates++;

            if(adding) root.AddConnection(from,to);
            else root.RemoveConnection(from,to);
            if(resolver==null)
            {
                input.Resolver=-1;
                input.SnapshotWriter=SnapshotSourceRank(sources[0]);
                sources[0].Sent=false;
                current.Mark(input.SnapshotWriter);
            }
            else
            {
                input.SnapshotWriter=-1;
                resolver.Read=sources.ToArray();
                resolver.Choices=new bool[sources.Count-1];
                resolver.Previous=new uint[sources.Count];
                resolver.Reusable=false;
                current.Mark(resolver.Rank);
            }
            BindSnapshotChoices();
            current.Mark(input.Consumer);
            Mixed=null;
            LocalChanges++;
            EditFallback=null;
            return true;
        }

        internal bool TryWire(SimChip chip,PinAddress from,PinAddress to,bool adding)
        {
            bool Reject(string reason) { EditFallback=reason; return false; }
            if(LocalEnabled && snapshot && chip==root && !OrderedExtension && single==null)
            {
                var input=chip.GetSimPinFromAddressWithChip(to).pin;
                var output=chip.GetSimPinFromAddressWithChip(from).pin;
                LastRouteRanks=LastRouteVisits=0;
                int writer=SnapshotSourceRank(output);
                if((uint)writer>=code.Length || code[writer].Chip!=output.parentChip ||
                    Array.IndexOf(code[writer].Write,output)<0)
                    writer=Array.FindIndex(code,o=>o.Chip==output.parentChip && Array.IndexOf(o.Write,output)>=0);
                if(output.isInput==(output.parentChip==root) && input.isInput==(input.parentChip!=root) &&
                    input.numInputConnections>=(adding?0:1) && (uint)writer<code.Length &&
                    code[input.Consumer].Chip==input.parentChip && code[writer].Chip==output.parentChip &&
                    Array.IndexOf(code[writer].Write,output)>=0 &&
                    (adding || output.ConnectedTargetPins.Contains(input)))
                {
                    if(input.numInputConnections>(adding?0:1))
                        return EditSnapshotConflict(input,output,from,to,writer,adding) || Reject("snapshot conflict");
                    var producerOp=code[writer];
                    if(adding && !code[input.Consumer].Stage && !producerOp.Stage && writer>=input.Consumer &&
                        !ReorderSnapshotRoutes(writer,input.Consumer)) return Reject("snapshot route order");
                    writer=producerOp.Rank;
                    if(adding) chip.AddConnection(from,to);
                    else chip.RemoveConnection(from,to);
                    input.SnapshotWriter=adding ? writer : -1;
                    output.Sent=false;
                    current.Mark(input.Consumer);
                    current.Mark(writer);
                    Mixed=null;
                    LocalChanges++;
                    EditFallback=null;
                    return true;
                }
            }
            if(!LocalEnabled || snapshot || Graph==null || chip!=root ||
               code.Length<2 || !code[0].Boundary || OrderedExtension)
                return Reject("order, snapshot, opaque or collapsed root");
            var source=chip.GetSimPinFromAddressWithChip(from).pin;
            var target=chip.GetSimPinFromAddressWithChip(to).pin;
            var producer=source.parentChip==root?code[0]:code[source.parentChip.Entry];
            var consumer=code[target.Consumer];
            bool self=source.parentChip==target.parentChip && source.parentChip!=root;
            bool nested=producer.Boundary && source.parentChip!=root || consumer.Boundary && target.parentChip!=root;
            if(self && nested) return Reject("self-wire across a boundary");
            var writers=nested?Writers(producer,source):null;
            if(!adding && !source.ConnectedTargetPins.Contains(target)) return Reject("missing route");
            int before=target.numInputConnections;
            Graph.Visited=Graph.Changed=0;
            if(adding) chip.AddConnection(from,to);
            else chip.RemoveConnection(from,to);
            if(target.numInputConnections==before) return Reject("rejected route");
            if(nested)
            {
                upstream=null;
                foreach(var op in writers) Graph.Replace(op.GraphId,Destinations(op));
                Components=Graph.Count;
            }
            else if(!producer.Boundary && !consumer.Boundary)
            {
                Graph.Edit(producer.GraphId,consumer.GraphId,adding);
                Components=Graph.Count;
            }
            // A transition to or from multiple drivers changes the scheduled
            // delivery set. Existing logic blocks, RAM and pin objects survive.
            if(before>1 || target.numInputConnections>1)
            {
                foreach(var op in code)
                    foreach(var p in op.Write)
                        p.DrivesConflict=p.ConnectedTargetPins.Any(t=>t.numInputConnections>1);
                recurrent=code.Where(o=>o.RequiresTick || o.Write.Any(p=>p.DrivesConflict)).ToArray();
            }
            if(self || order!=null)
            {
                // Recreate the ordering preview, keeping existing operation IDs
                // and queued timers. No stale shared pin crosses a new loop.
                DetachSignals();
                aliases.Clear();
                if(timerRanks==null) timerRanks=Enumerable.Range(0,code.Length).ToArray();
                root.Template=null;
                order=new LocalOrder(this);
            }
            // ApplyModifications forces an ordered tick before event dispatch.
            // Its AfterOrderPass compiles the final bindings once per batch.
            Mixed=null;
            LocalChanges++;
            EditFallback=null;
            return true;
        }
    }
}
