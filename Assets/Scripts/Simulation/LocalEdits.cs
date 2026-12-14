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
        readonly List<int>[] forward;
        List<int>[] reverse;
        readonly int[] component;
        readonly Dictionary<int,HashSet<int>> members=new();
        internal int Visited, Changed, Count;

        internal EditableGraph(List<int>[] edges,int[] components,int count)
        {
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
        internal void Edit(int a,int b,bool adding)
        {
            Visited=Changed=0;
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
        internal bool TryWire(SimChip chip,PinAddress from,PinAddress to,bool adding)
        {
            bool Reject(string reason) { EditFallback=reason; return false; }
            if(!LocalEnabled || snapshot || Graph==null || order!=null || chip!=root ||
               code.Length<2 || !code[0].Boundary || OrderedExtension)
                return Reject("order, snapshot, opaque or collapsed root");
            var source=chip.GetSimPinFromAddressWithChip(from).pin;
            var target=chip.GetSimPinFromAddressWithChip(to).pin;
            var producer=source.parentChip==root?code[0]:code[source.parentChip.Entry];
            var consumer=code[target.Consumer];
            if(source.parentChip==target.parentChip && source.parentChip!=root ||
               producer.Boundary && source.parentChip!=root || consumer.Boundary && target.parentChip!=root)
                return Reject("self wire or hierarchical route");
            if(!adding && !source.ConnectedTargetPins.Contains(target)) return Reject("missing route");
            int before=target.numInputConnections;
            Graph.Visited=Graph.Changed=0;
            if(adding) chip.AddConnection(from,to);
            else chip.RemoveConnection(from,to);
            if(target.numInputConnections==before) return Reject("rejected route");
            if(!producer.Boundary && !consumer.Boundary)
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
            Mixed=null;
            LocalChanges++;
            EditFallback=null;
            return true;
        }
    }
}
