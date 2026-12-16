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
        List<int>[] forward;
        bool shared;
        List<int>[] reverse;
        int[] component;
        readonly Dictionary<int,HashSet<int>> members=new();
        readonly Stack<int> vacant=new();
        internal int Visited, Changed, Count;

        internal EditableGraph(List<int>[] edges,int[] components,int count,bool shared=false)
        {
            this.shared=shared;
            forward=edges;
            component=components;
            Count=count;
        }
        void Index()
        {
            reverse=new List<int>[forward.Length];
            for(int i=0;i<forward.Length;i++)
            {
                int c=component[i];
                if(c!=i)
                {
                    if(!members.TryGetValue(c,out var set)) members.Add(c,set=new HashSet<int>{c});
                    set.Add(i);
                }
                foreach(int j in forward[i]) (reverse[j]??=new List<int>()).Add(i);
            }
        }
        HashSet<int> Visit(int start,List<int>[] links,HashSet<int> limit=null)
        {
            var seen=new HashSet<int>{start};
            var todo=new Stack<int>();
            todo.Push(start);
            while(todo.Count!=0)
            {
                int i=todo.Pop();
                Visited++;
                if(links[i]==null) continue;
                foreach(int j in links[i])
                    if((limit==null || limit.Contains(j)) && seen.Add(j)) todo.Push(j);
            }
            return seen;
        }
        internal void Replace(int source,List<int> targets)
        {
            // Keep multiplicities when two nested paths reach the same stage.
            var delta=new Dictionary<int,int>();
            foreach(int i in forward[source]) delta[i]=delta.GetValueOrDefault(i)-1;
            foreach(int i in targets) delta[i]=delta.GetValueOrDefault(i)+1;
            foreach(var pair in delta)
                for(int n=0;n<Math.Abs(pair.Value);n++) Edit(source,pair.Key,pair.Value>0);
        }

        internal int ComponentOf(int id) => component[id];

        internal void Reserve(int count)
        {
            int extra=count-vacant.Count;
            if(extra<=0) return;
            int first=forward.Length;
            Array.Resize(ref forward,first+extra);
            Array.Resize(ref component,first+extra);
            if(reverse!=null) Array.Resize(ref reverse,first+extra);
            for(int i=first+extra-1;i>=first;i--)
            {
                forward[i]=new List<int>();
                component[i]=i;
                vacant.Push(i);
            }
        }

        internal int AddVertex()
        {
            Count++;
            return vacant.Pop();
        }

        internal bool RemoveVertex(int id)
        {
            if(reverse==null) Index();
            if(forward[id].Count!=0 || reverse[id]?.Count>0 || component[id]!=id || members.ContainsKey(id))
                return false;
            vacant.Push(id);
            Count--;
            return true;
        }

        internal void Edit(int a,int b,bool adding)
        {
            Visited=Changed=0;
            if(shared)
            {
                component=(int[])component.Clone();
                forward=forward.Select(row=>new List<int>(row)).ToArray();
                shared=false;
            }
            if(reverse==null) Index();
            int ca=component[a], cb=component[b];
            if(adding)
            {
                forward[a].Add(b);
                (reverse[b]??=new List<int>()).Add(a);
                if(ca==cb) return;
                var possible=Visit(b,forward);
                if(!possible.Contains(a)) return;
                var merged=Visit(a,reverse,possible);
                var replaced=new HashSet<int>();
                foreach(int i in merged) replaced.Add(component[i]);
                foreach(int id in replaced) members.Remove(id);
                Count-=replaced.Count-1;
                foreach(int i in merged) component[i]=ca;
                members[ca]=merged;
                Changed=merged.Count;
            }
            else
            {
                forward[a].Remove(b);
                reverse[b].Remove(a);
                if(ca!=cb || !members.TryGetValue(ca,out var previous)) return;
                // A remaining path from a to b replaces the deleted edge.
                if(Visit(a,forward,previous).Contains(b)) return;
                int[] ids=previous.ToArray();
                var local=new Dictionary<int,int>();
                for(int i=0;i<ids.Length;i++) local.Add(ids[i],i);
                var edges=new List<int>[ids.Length];
                for(int i=0;i<ids.Length;i++)
                {
                    edges[i]=new List<int>();
                    foreach(int dest in forward[ids[i]])
                        if(local.TryGetValue(dest,out var to)) edges[i].Add(to);
                }
                var split=DefinitionCompiler.Components(edges);
                members.Remove(ca);
                Count--;
                for(int i=0;i<ids.Length;i++)
                {
                    int c=component[ids[i]]=ids[split[i]];
                    if(c==ids[i]) { Count++; continue; }
                    if(!members.TryGetValue(c,out var set)) members.Add(c,set=new HashSet<int>{c});
                    set.Add(ids[i]);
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
                Graph.Reserve(insert);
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
            if(added!=null) { root.AddSubChip(child); SectionsAdded++; }
            else { root.RemoveSubChip(removed); SectionsRemoved++; }
            LastReused=retained.Length;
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
                if(!op.Boundary || op.Write==op.Chip.InputPins) op.Chip.Entry=i;
                else op.Chip.Exit=i;
            }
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

        internal bool TryWire(SimChip chip,PinAddress from,PinAddress to,bool adding)
        {
            bool Reject(string reason) { EditFallback=reason; return false; }
            if(LocalEnabled && snapshot && chip==root && !OrderedExtension && single==null)
            {
                var input=chip.GetSimPinFromAddressWithChip(to).pin;
                var output=chip.GetSimPinFromAddressWithChip(from).pin;
                // Stages cut the zero-delay path. A route-to-route edge is
                // local only if the current order is still topological.
                int writer=output.parentChip==root ? output.Consumer : output.parentChip.Entry;
                if((uint)writer>=code.Length || code[writer].Chip!=output.parentChip ||
                    Array.IndexOf(code[writer].Write,output)<0)
                    writer=Array.FindIndex(code,o=>o.Chip==output.parentChip && Array.IndexOf(o.Write,output)>=0);
                if(output.isInput==(output.parentChip==root) && input.isInput==(input.parentChip!=root) &&
                    input.numInputConnections==(adding?0:1) && (uint)writer<code.Length &&
                    (code[input.Consumer].Stage || code[writer].Stage || writer<input.Consumer) &&
                    code[input.Consumer].Chip==input.parentChip && code[writer].Chip==output.parentChip &&
                    Array.IndexOf(code[writer].Write,output)>=0 &&
                    (adding || output.ConnectedTargetPins.Contains(input)))
                {
                    if(adding) chip.AddConnection(from,to);
                    else chip.RemoveConnection(from,to);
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
