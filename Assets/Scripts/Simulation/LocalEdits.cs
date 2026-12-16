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

        internal int AddVertex()
        {
            Count++;
            if(vacant.Count!=0) return vacant.Pop();
            int id=forward.Length;
            Array.Resize(ref forward,id+1);
            Array.Resize(ref component,id+1);
            if(reverse!=null) Array.Resize(ref reverse,id+1);
            forward[id]=new List<int>();
            component[id]=id;
            return id;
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

        // A disconnected primitive has no outstanding deliveries after the
        // ordered edit pass. Keep every other operation, region and native
        // allocation alive. Only the rank-indexed queues change capacity.
        internal bool TryPrimitive(SimChip owner,SimChip added,int removed)
        {
            if(!LocalEnabled || owner!=root || snapshot || Graph==null || order!=null ||
               !noCallbacks || single!=null || !code[0].Boundary || root.Exit!=code.Length-1) return false;
            var child=added ?? root.TryGetSubChipFromID(removed).chip;
            if(child==null || !child.IsBuiltin || child.Template?.Extension!=null ||
               !(child.ChipType is ChipType.Nand or ChipType.TriStateBuffer ||
                 DefinitionCompiler.IsRoute(child.ChipType))) return false;
            if(child.InputPins.Any(p=>p.numInputConnections!=0) ||
               child.OutputPins.Any(p=>p.ConnectedTargetPins.Length!=0)) return false;
            int at=added==null ? child.Entry : root.Exit;
            if(added==null && (code[at].Chip!=child || !Graph.RemoveVertex(code[at].GraphId))) return false;
            int count=code.Length+(added==null?-1:1);
            var revised=new Op[count];
            Array.Copy(code,revised,at);
            if(added!=null)
            {
                root.AddSubChip(added);
                added.Entry=at;
                revised[at]=new Op {Chip=added,Read=added.InputPins,Write=added.OutputPins,
                    GraphId=Graph.AddVertex(),Rank=-1};
                revised[^1]=code[^1];
            }
            else
            {
                root.RemoveSubChip(removed);
                Array.Copy(code,at+1,revised,at,count-at);
                aliases.RemoveAll(x=>x.source.parentChip==child || x.input.parentChip==child);
            }
            code=revised;
            spare=new Op[count];
            for(int i=at;i<count;i++)
            {
                var op=code[i];
                SetRank(op,i);
                if(op.Boundary && op.Chip.Exit==i+(added==null?1:-1)) op.Chip.Exit=i;
                else op.Chip.Entry=i;
            }
            root.Exit=count-1;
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
                // A stage-to-stage wire cannot change the zero-delay route
                // ordering. Do not move a stage write into the read phase.
                if(output.parentChip!=root && input.parentChip!=root &&
                    input.isInput && !output.isInput && input.numInputConnections==(adding?0:1) &&
                    code[input.Consumer].Stage && code[output.parentChip.Entry].Stage &&
                    code[input.Consumer].Chip==input.parentChip && code[output.parentChip.Entry].Chip==output.parentChip &&
                    (adding || output.ConnectedTargetPins.Contains(input)))
                {
                    if(adding) chip.AddConnection(from,to);
                    else chip.RemoveConnection(from,to);
                    output.Sent=false;
                    current.Mark(input.Consumer);
                    current.Mark(output.parentChip.Entry);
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
