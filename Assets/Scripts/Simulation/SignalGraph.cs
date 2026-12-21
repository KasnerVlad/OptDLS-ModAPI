using System;
using System.Collections.Generic;
using DLS.Description;

namespace DLS.Simulation
{
    internal sealed partial class EventPlan
    {
        // A boundary is a set of independent port transfers, not a vertex
        // connecting every input of a custom chip to every output.
        readonly List<(SimPin source,SimPin input)> aliases=new();
        internal int Components,FeedbackEdges,SharedSlots,Deliveries,ReusedResolutions;
        bool bound;

        // Only a new, never-executed instance of the exact immutable opening
        // definition can reuse this layout. Mutable edits copy before writing.
        internal sealed class LinkImage
        {
            internal EditableGraph.Image Graph;
            internal int Count,Feedback;
            internal bool Tables,Native;
            internal (int rank,int source,int target)[] Aliases;
        }

        void LinkSignals(Action checkpoint)
        {
            var template=checkpoint!=null && root.Template?.Interactive==true && order==null &&
                Simulator.ShareSignals ? root.Template : null;
            if(template?.WarmLinks is { } cached && cached.Graph.Forward.Length==code.Length &&
                cached.Tables==Simulator.UseTables && cached.Native==Simulator.Native)
            {
                for(int i=0;i<code.Length;i++) code[i].GraphId=i;
                foreach(var (rank,source,target) in cached.Aliases)
                {
                    var p=code[rank].Write[source];
                    aliases.Add((p,p.ConnectedTargetPins[target]));
                }
                Components=cached.Count;
                FeedbackEdges=cached.Feedback;
                if(LocalEnabled && code.Length>1 && code[0].Boundary)
                    Graph=new EditableGraph(cached.Graph);
                return;
            }
            var edges=new List<int>[code.Length];
            for(int i=0;i<edges.Length;i++) edges[i]=new List<int>();
            var pending=new Stack<SimPin>();
            var seen=new HashSet<SimPin>();
            foreach(var op in code)
            {
                if((op.Rank&1023)==0) checkpoint?.Invoke();
                if(op.Boundary) continue;
                foreach(var output in op.Write)
                {
                    seen.Clear();
                    pending.Push(output);
                    while(pending.Count!=0)
                    {
                        var from=pending.Pop();
                        foreach(var pin in from.ConnectedTargetPins)
                        {
                            var consumer=code[pin.Consumer];
                            if(consumer.Boundary)
                            {
                                if(seen.Add(pin)) pending.Push(pin);
                            }
                            else edges[op.Rank].Add(pin.Consumer);
                        }
                    }
                }
            }
            var image=root.Template?.Image;
            int[] layout=null;
            if(image!=null)
            {
                layout=new int[code.Length];
                for(int i=0;i<code.Length;i++)
                {
                    var o=code[i];
                    layout[i]=unchecked((int)o.Chip.ChipType*397 ^ o.Chip.ID ^ (o.Boundary?1<<30:0) ^
                        (o.Region!=null?1<<29:0) ^ (o.Native!=null?1<<28:0));
                }
            }
            var component=image?.BindComponents(edges,layout,checkpoint)??DefinitionCompiler.Components(edges);
            for(int i=0;i<edges.Length;i++)
            {
                code[i].GraphId=i;
                if(component[i]==i) Components++;
                foreach(int j in edges[i]) if(component[i]==component[j]) FeedbackEdges++;
            }
            // Never alias a delayed write, a resolver, a feedback edge or a
            // boundary whose delivery may be later than the producer's write.
            if(order!=null || !Simulator.ShareSignals) return;
            bool editable=LocalEnabled && code.Length>1 && code[0].Boundary;
            var graph=editable || template!=null ? new EditableGraph.Image(edges,component,Components,checkpoint) : null;
            if(editable) Graph=new EditableGraph(graph);
            var locations=template==null ? null : new List<(int,int,int)>();
            foreach(var op in code)
            {
                if(op.Boundary && op.Chip!=root) continue;
                for(int i=0;i<op.Write.Length;i++)
                for(int j=0;j<op.Write[i].ConnectedTargetPins.Length;j++)
                {
                    var source=op.Write[i];
                    var target=source.ConnectedTargetPins[j];
                    if(!target.isInput || target.numInputConnections!=1 ||
                       component[op.Rank]==component[target.Consumer]) continue;
                    var consumer=code[target.Consumer];
                    if(consumer.Boundary || !consumer.Chip.IsBuiltin) continue;
                    var kind=consumer.Chip.ChipType;
                    if(kind is ChipType.Nand or ChipType.TriStateBuffer || DefinitionCompiler.IsRoute(kind))
                    {
                        aliases.Add((source,target));
                        locations?.Add((op.Rank,i,j));
                    }
                }
            }
            if(template!=null)
                template.WarmLinks=new LinkImage { Graph=graph,Count=Components,
                    Tables=Simulator.UseTables,Native=Simulator.Native,Feedback=FeedbackEdges,Aliases=locations.ToArray() };
        }

        void BindSignals()
        {
            if(bound) return;
            bound=true;
            foreach(var (source,input) in aliases)
            {
                if(input.State!=source.State || input.latestSourceID!=source.ID ||
                   input.latestSourceParentChipID!=source.parentChip.ID) continue;
                input.Driver=source;
                SharedSlots++;
            }
        }

        internal void DetachSignals()
        {
            if(!bound) return;
            foreach(var pair in aliases) pair.input.Detach();
            bound=false;
            SharedSlots=0;
        }

        // Retain the exact delivery point in the rank stream, even if the
        // producer itself has no work. Every additional driver consumes PCG.
        void Deliver(Op op)
        {
            foreach(var source in op.Write)
            {
                if(!source.DrivesConflict) continue;
                foreach(var target in source.ConnectedTargetPins)
                    if(target.numInputConnections>1)
                    {
                        Links++;
                        Deliveries++;
                        uint old=target.State;
                        target.ReceiveInput(source,false);
                        if(old!=target.State) Mark(target.Consumer,op.Rank,false);
                    }
            }
        }

        void ResolveSnapshot(Op op,bool publishing)
        {
            var target=op.Resolve;
            if(op.Reusable)
            {
                bool same=true;
                for(int i=0;i<op.Read.Length;i++)
                    if(op.Previous[i]!=op.Read[i].State) { same=false; break; }
                if(same) { ReusedResolutions++; return; }
            }
            uint old=target.State;
            if(splitResolvers && indexed && op is ResolverOp resolver && resolver.PrefixRevision!=choiceRevision)
                RefreshPrefix(resolver);
            uint state=indexed ? op.ChoicePrefix.Apply(decisionSeed) : 0;
            op.Reusable=true;
            target.Copy(op.Read[0]);
            op.Previous[0]=target.State;
            for(int i=1;i<op.Read.Length;i++)
            {
                uint a=target.State,b=op.Previous[i]=op.Read[i].State;
                if(((a^b) & ~((a|b)>>16) & 0xffffu)!=0) op.Reusable=false;
                target.Resolve(op.Read[i],indexed ? Simulator.RandomBool(ref state) : op.Choices[i-1]);
            }
            if(indexed) TrackResolver(op);
            if(target.State!=old) Mark(target.Consumer,op.Rank,publishing);
        }
    }
}
