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

        internal void Edit(int a,int b,bool adding,bool knownForward=false)
        {
            Visited=Changed=0;
            int ca=ComponentOf(a), cb=ComponentOf(b);
            var outputs=Writable(a,false);
            var inputs=Writable(b,true);
            if(adding)
            {
                outputs.Add(b);
                inputs.Add(a);
                if(ca==cb || knownForward) return;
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
        // A verified flat plan can retain its queue marks. Other plans use
        // the ordered tick to rebuild readiness and reschedule timers.
        internal int SectionsAdded, SectionsRemoved, LastReused;
        bool spareHasReferences;
#if SIM_TEST || UNITY_EDITOR
        internal long OrderedMoves,OrderedGrowth,RetainedSections;
        internal long OrderedTimerWakes;
        internal int OrderedTimerCount => calendar.Count;
        internal long OrderedDeadline(SimChip chip)
        {
            var op=code[chip.Entry];
            if(op.Chip!=chip || op.Rank!=chip.Entry || op.TimerId!=chip.Entry)
                throw new InvalidOperationException("Inconsistent flat timer owner");
            return calendar.Deadline(op.TimerId);
        }
        internal int OrderedCapacity => code.Length;
        // Deliberately mark different owners on each side of a leaf boundary.
        // Compare by operation identity even when deletion moves the last child.
        internal Func<bool> ProbeSectionQueues(bool dense)
        {
            var live=new HashSet<Op>();
            var later=new HashSet<Op>();
            var known=new HashSet<Op>(ActiveCode);
            for(int i=0;i<codeCount;i++)
            {
                if(dense || i%3==0 || i==root.Exit) current.Mark(i);
                if(i%5==1 || i==root.Exit-1) next.Mark(i);
                if(current.Contains(i)) live.Add(code[i]);
                if(next.Contains(i)) later.Add(code[i]);
            }
            return () =>
            {
                for(int i=0;i<codeCount;i++)
                    if(current.Contains(i)!=(!known.Contains(code[i]) || live.Contains(code[i])) ||
                       next.Contains(i)!=later.Contains(code[i]) || code[i].Rank!=i ||
                       calendar.Deadline(i)!=-1) return false;
                return current.FirstAtOrAfter(codeCount)<0 && next.FirstAtOrAfter(codeCount)<0;
            };
        }
        internal Func<bool> CaptureOrderedStorage()
        {
            var a=code;
            var b=spare;
            return () =>
            {
                if(!(code==a && spare==b || code==b && spare==a)) return false;
                for(int i=codeCount;i<code.Length;i++) if(code[i]!=null || spare[i]!=null) return false;
                return true;
            };
        }
#endif
        // Inspect only the changed range. Reallocate a category once if it
        // gains or loses members, even for a subtree with many clocks.
        void UpdateSectionLists(Op[] ops,int start,int count,bool insert)
        {
            var changed=new ArraySegment<Op>(ops,start,count);
            void Patch<T>(ref T[] entries,IEnumerable<T> delta)
            {
                var items=delta.ToArray();
                if(items.Length==0) return;
                if(insert)
                {
                    int offset=entries.Length;
                    Array.Resize(ref entries,offset+items.Length);
                    items.CopyTo(entries,offset);
                }
                else
                {
                    var removed=new HashSet<T>(items);
                    entries=Array.FindAll(entries,x=>!removed.Contains(x));
                }
            }
            Patch(ref regions,changed.Where(o=>o.Region!=null).Select(o=>o.Region));
            Patch(ref keys,changed.Where(o=>o.Chip.ChipType==ChipType.Key));
            Patch(ref pulses,changed.Where(o=>o.Chip.ChipType==ChipType.Pulse));
            Patch(ref clocks,changed.Where(o=>o.Chip.ChipType==ChipType.Clock));
            Patch(ref recurrent,changed.Where(o=>o.RequiresTick || o.Write.Any(p=>p.DrivesConflict)));
        }

        internal bool TrySection(SimChip owner,SimChip added,int removed)
        {
            if(snapshot) return TrySnapshotSection(owner,added,removed);
            if(!LocalEnabled || owner!=root || Graph==null || order!=null ||
               !noCallbacks || single!=null || !code[0].Boundary || root.Exit!=codeCount-1) return false;
            var child=added ?? root.TryGetSubChipFromID(removed).chip;
            if(child==null || child.InputPins.Any(p=>p.numInputConnections!=0) ||
               child.OutputPins.Any(p=>p.ConnectedTargetPins.Length!=0)) return false;

            using var section=added==null ? null : new EventPlan(child,false,section:true);
            if(section!=null && (section.order!=null ||
               section.code.Any(o=>o.Chip.Template?.Extension!=null))) return false;
            int at=added==null ? child.Entry : root.Exit;
            if(added==null && ((uint)at>=codeCount || code[at].Chip!=child)) return false;
            int drop=added!=null ? 0 : code[at].Boundary ? child.Exit-at+1 : 1;
            int insert=section?.code.Length??0;
            int count=checked(codeCount-drop+insert);
            bool keepOrder=CanKeepSectionOrder(section,at);
            LastReused=codeCount-drop;
            if(added!=null)
            {
                // Append before the root exit. Only a capacity change needs
                // to copy the existing prefix. Reindex fills spare from scratch.
                if(count>code.Length)
                {
                    int capacity=OrderedCapacityFor(count);
                    var expanded=new Op[capacity];
                    var scratch=new Op[capacity];
                    Array.Copy(code,expanded,at);
                    expanded[count-1]=code[at];
                    code=expanded;
                    spare=scratch;
                    spareHasReferences=false;
#if SIM_TEST || UNITY_EDITOR
                    OrderedGrowth++;
                    OrderedMoves+=at;
#endif
                }
                else code[count-1]=code[at];
#if SIM_TEST || UNITY_EDITOR
                OrderedMoves++;
#endif
                foreach(var op in section.code) op.GraphId=Graph.AddVertex();
                section.code.CopyTo(code,at);
                UpdateSectionLists(code,at,insert,true);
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
                UpdateSectionLists(code,at,drop,false);
                root.RemoveSubChip(removed);
                SectionsRemoved++;
            }
            int moved=added!=null ? insert : CloseOrderedGap(at,drop,count);
            codeCount=count;
            for(int i=at;i<at+moved;i++)
            {
                var op=code[i];
                bool exit=op.ExitBoundary;
                SetRank(op,i);
                if(exit) op.Chip.Exit=i;
                else op.Chip.Entry=i;
            }
            root.Exit=count-1;
            SetRank(code[root.Exit],root.Exit);
            if(added!=null)
                for(int i=at;i<at+insert;i++)
                    if(!code[i].Boundary) Graph.Replace(code[i].GraphId,Destinations(code[i]));
            PrepareOrderedQueues(count,keepOrder,at,added!=null);
            Components=Graph.Count;
            upstream=null;
            Mixed=null;
            if(keepOrder)
            {
                KeepSectionOrder(at,added!=null);
#if SIM_TEST || UNITY_EDITOR
                RetainedSections++;
#endif
            }
            else ResetStableWires();
            reindexChildren=true;
            LocalChanges++;
            EditFallback=null;
            return true;
        }

        // The public order is determined independently of physical ranks.
        // Fill a hole from the tail only if this cannot split a nested chip.
        // Graph IDs belong to operations, independently of their rank.
        int CloseOrderedGap(int at,int drop,int count)
        {
            int remaining=count-1-at;
            int moved=Math.Min(drop,remaining);
            int from=codeCount-1-moved;
            for(int i=from;i<codeCount-1;i++)
                if(code[i].Boundary)
                {
                    from=at+drop;
                    moved=remaining;
                    break;
                }
            if(moved!=0) Array.Copy(code,from,code,at,moved);
            code[count-1]=code[codeCount-1];
            Array.Clear(code,count,drop);
            // A local tick may never swap buffers again. Release references
            // left by the last full permutation, including interior slots.
            if(spareHasReferences)
            {
                Array.Clear(spare,0,codeCount);
                spareHasReferences=false;
            }
#if SIM_TEST || UNITY_EDITOR
            OrderedMoves+=moved+1;
#endif
            return moved;
        }

        int OrderedCapacityFor(int count) =>
            checked((Math.Max(count,current.Layout.Count+current.Layout.Count/4)+63)&~63);

        static void CopyMarks(DLS.Kernel.Tree64 source,DLS.Kernel.Tree64 target)
        {
            for(int rank=source.FirstRank();rank>=0;rank=source.FirstAtOrAfter(rank+1))
                target.Mark(rank);
        }

        static void MoveSectionMarks(DLS.Kernel.Tree64 queue,int at,int exit,bool adding)
        {
            if(queue.Empty) return;
            if(adding)
            {
                if(queue.Unmark(at)) queue.Mark(exit);
                return;
            }
            queue.Unmark(at);
            if(at!=exit && queue.Unmark(exit)) queue.Mark(at);
            if(queue.Unmark(exit+1)) queue.Mark(exit);
        }

        void PrepareOrderedQueues(int count,bool keepOrder,int at,bool adding)
        {
            if(count>current.Layout.Count) GrowOrderedQueues(count,keepOrder);
            if(keepOrder)
            {
                MoveSectionMarks(current,at,count-1,adding);
                MoveSectionMarks(next,at,count-1,adding);
                // The new root exit was the last child before removal.
                // No timer belongs to the root exit itself.
                if(!adding) calendar.RemoveAndMoveLast(at,count-1);
            }
            else
            {
                if(!current.Empty) current.MarkPrefix(0);
                if(!next.Empty) next.MarkPrefix(0);
                calendar.Clear();
            }
        }

        void GrowOrderedQueues(int count,bool keepOrder)
        {
            int capacity=OrderedCapacityFor(count);
            var layout=new DLS.Kernel.Tree64Layout(capacity);
            var live=new DLS.Kernel.Tree64(layout);
            DLS.Kernel.Tree64 later=null;
            DLS.Kernel.Calendar timers=null;
            try
            {
                later=new DLS.Kernel.Tree64(layout);
                timers=new DLS.Kernel.Calendar(capacity);
                if(keepOrder)
                {
                    CopyMarks(current,live);
                    CopyMarks(next,later);
                    calendar.CopyActiveTo(timers);
                }
                // LocalOrder may be enabled by a later self-wire. Its staging
                // buffer must accommodate every newly added operation.
                Array.Resize(ref buffer,capacity);
            }
            catch
            {
                live.Dispose();
                later?.Dispose();
                timers?.Dispose();
                throw;
            }
            current.Dispose();
            next.Dispose();
            calendar.Dispose();
            current=live;
            next=later;
            calendar=timers;
        }

        static readonly bool EditSnapshotSections=Array.IndexOf(Environment.GetCommandLineArgs(),"-rebuildSnapshotSections")<0;

        bool TrySnapshotSection(SimChip owner,SimChip added,int removed)
        {
            if(!LocalEnabled || !EditSnapshotSections || owner!=root || single!=null || !splitResolvers ||
               commitCount!=0 || !SnapshotAt(root.Entry).Boundary) return false;
            var child=added ?? root.TryGetSubChipFromID(removed).chip;
            if(child==null || child.InputPins.Any(p=>p.numInputConnections!=0) ||
               child.OutputPins.Any(p=>p.ConnectedTargetPins.Length!=0)) return false;

            using var section=added==null ? null : new EventPlan(child,true,section:true);
            if(section!=null && section.code.Any(o=>o.Chip.Template?.Extension!=null)) return false;

            if(tail==null)
            {
                tail=new SnapshotTail(code.Length+1);
                tail.Reserve(section?.code.Length??0);
            }
            SectionOpsTouched=0;
            int previousDraws=drawTotal;
            if(section!=null)
            {
                LastReused=Count;
                InsertSnapshotTree(section);
                root.AddSubChip(child);
                SectionsAdded++;
            }
            else
            {
                RemoveSnapshotTree(child);
                LastReused=Count;
                root.RemoveSubChip(removed);
                SectionsRemoved++;
            }
            if(drawTotal!=previousDraws) snapshotAdvance=new PcgAdvance(drawTotal);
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
               codeCount<2 || ReferenceEquals(root.InputPins,root.OutputPins)) return false;
            var entry=SnapshotAt(root.Entry);
            if(entry==null || !entry.Boundary || entry.Chip!=root || entry.Write!=root.InputPins) return false;
            var exit=SnapshotAt(root.Exit);
            if(exit==null || !exit.ExitBoundary || exit.Chip!=root || exit.Write!=root.OutputPins) return false;
            if(added!=null) root.AddPin(added,added.isInput);
            else
            {
                var pin=root.IndexedPort(removed)??root.InputPins.Concat(root.OutputPins).FirstOrDefault(p=>p.ID==removed);
                if(pin==null || pin.ConnectedTargetPins.Length!=0 || pin.numInputConnections!=0) return false;
                root.RemovePin(removed);
            }
            ResetStableWires();
            entry.Read=entry.Write=root.InputPins;
            exit.Read=exit.Write=root.OutputPins;
            if(added!=null) added.Consumer=added.isInput?entry.Rank:exit.Rank;
            AppendRootSlot(added);
            if(external.Length!=root.InputPins.Length) external=new uint[root.InputPins.Length];
            MarkSnapshot(entry.Rank);
            MarkSnapshot(exit.Rank);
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
                foreach(var op in ActiveCode)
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
        // Keep the source pin itself. Its current rank can be looked up after
        // a permutation without scanning an entire boundary's output array.
        static void IndexSnapshotWriter(Op op)
        {
            if(!op.ExitBoundary) op.Chip.Entry=op.Rank;
            else op.Chip.Exit=op.Rank;
            foreach(var source in op.Write)
            foreach(var dest in source.ConnectedTargetPins)
                if(dest.numInputConnections==1) dest.SnapshotSource=source;
        }

        int SnapshotSourceRank(SimPin output)
        {
            if(output==null) return -1;
            var owner=output.parentChip;
            if(owner==root) return output.Consumer;
            int entry=owner.Entry;
            if((uint)entry>=SnapshotLimit || SnapshotAt(entry).Chip!=owner) return -1;
            return !output.isInput && SnapshotAt(entry).Boundary ? owner.Exit : entry;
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
                var op=SnapshotAt(rank);
                LastRouteVisits++;
                if(op.Resolve!=null)
                {
                    if(op.Resolve.Consumer<=writer) work.Push(op.Resolve.Consumer);
                    continue;
                }
                foreach(var source in op.Write)
                foreach(var target in source.ConnectedTargetPins)
                {
                    int nextRank=!splitResolvers && target.numInputConnections>1 ? target.Resolver : target.Consumer;
                    if(nextRank<=writer) work.Push(nextRank);
                }
            }
            work.Push(writer);
            while(work.Count>0)
            {
                int rank=work.Pop();
                if(after.Contains(rank)) return false;
                if(!before.Add(rank)) continue;
                var op=SnapshotAt(rank);
                LastRouteVisits++;
                foreach(var pin in op.Read)
                {
                    if(op.Resolve==null && pin.numInputConnections==0) continue;
                    if(splitResolvers && pin.numInputConnections>1)
                    {
                        foreach(var source in ResolverAt(pin.Resolver).Read)
                        {
                            int sourceRank=SnapshotSourceRank(source);
                            if((uint)sourceRank>=SnapshotLimit) return false;
                            if(sourceRank>=reader && !SnapshotAt(sourceRank).Stage) work.Push(sourceRank);
                        }
                        continue;
                    }
                    int parent=op.Resolve!=null ? SnapshotSourceRank(pin) :
                        pin.numInputConnections>1 ? pin.Resolver : SnapshotSourceRank(pin.SnapshotSource);
                    if((uint)parent>=SnapshotLimit) return false;
                    if(parent>=reader && !SnapshotAt(parent).Stage) work.Push(parent);
                }
            }

            // Both sets are disjoint. A predecessor cannot move ahead of
            // one of its own inputs and a successor cannot pass a consumer.
            int[] ranks=before.Concat(after).OrderBy(r=>r).ToArray();
            var moved=new (Op op,bool now,bool later)[ranks.Length];
            int lo=0,hi=before.Count;
            foreach(int rank in ranks)
            {
                var op=SnapshotAt(rank);
                if(op.Stage) return false;
                bool extra=rank>=code.Length;
                if((extra ? tail.Timers.Deadline(rank-tail.Start) : calendar.Deadline(op.TimerId))>=0) return false;
                moved[before.Contains(rank) ? lo++ : hi++]=extra
                    ? (op,tail.Routes.Contains(rank-tail.Start),false)
                    : (op,current.Contains(rank),next.Contains(rank));
            }
            foreach(int rank in ranks)
            {
                if(rank>=code.Length) tail.Routes.Unmark(rank-tail.Start);
                else
                {
                    current.Unmark(rank);
                    next.Unmark(rank);
                }
            }
            for(int i=0;i<ranks.Length;i++)
            {
                int rank=ranks[i];
                var (op,now,later)=moved[i];
                if(rank<code.Length) code[rank]=op; else tail[rank]=op;
                // The conflict list and driver order, hence PCG offsets,
                // stay intact. Only the queue position of a resolver moves.
                if(splitResolvers && op.Rank!=rank)
                {
                    foreach(var pin in op.Read)
                    {
                        if(pin.numInputConnections<=1) continue;
                        var resolver=ResolverAt(pin.Resolver);
                        ResolverMoves++;
                        if(!resolver.Pending) continue;
                        UnqueueResolver(resolver);
                        pin.Consumer=rank;
                        QueueResolver(resolver);
                    }
                }
                if(op.Resolve!=null && op.Rank!=rank) ResolverMoves++;
                SetRank(op,rank);
                if(op.Resolve==null) IndexSnapshotWriter(op);
                if(now) MarkSnapshot(rank);
                if(later) next.Mark(rank);
            }
            LastRouteRanks=ranks.Length;
            RouteReorders++;
            return true;
        }

        internal int ResolverAdds, ResolverRemoves, ResolverUpdates;
        internal static bool EditSnapshotBuses=Array.IndexOf(Environment.GetCommandLineArgs(),"-rebuildSnapshotBuses")<0;

        bool EditSnapshotConflict(SimChip owner,SimPin input,SimPin output,PinAddress from,PinAddress to,int writer,bool adding)
        {
            if(!splitResolvers || !EditSnapshotBuses || !noCallbacks || commitCount!=0 || input.Driver!=null) return false;
            int count=input.numInputConnections;
            ResolverOp resolver=null;
            var sources=new List<SimPin>(count+1);
            if(count==1)
            {
                var old=input.SnapshotSource;
                if(!adding || (uint)SnapshotSourceRank(old)>=SnapshotLimit) return false;
                sources.Add(old);
            }
            else
            {
                if(input.Resolver>=pinCapacity || input.Resolver<0 && input.parentChip!=root) return false;
                resolver=ResolverAt(input.Resolver);
                if(resolver==null || resolver.Resolve!=input || resolver.Read.Length!=count) return false;
                sources.AddRange(resolver.Read);
            }
            if(adding)
            {
                int reader=input.Consumer;
                if(!SnapshotAt(reader).Stage && !SnapshotAt(writer).Stage && writer>=reader &&
                   !ReorderSnapshotRoutes(writer,reader)) return false;
                // Slot order follows definition traversal, including port order.
                int pos=sources.FindIndex(p=>output.Resolver<p.Resolver);
                sources.Insert(pos<0 ? sources.Count : pos,output);
            }
            else if(!sources.Remove(output)) return false;

            if(resolver==null)
            {
                resolver=new ResolverOp { Resolve=input, Write=new[]{input} };
                InsertResolver(resolver,PrecedingResolver(input.Resolver));
                ResolverAdds++;
            }
            else if(sources.Count==1)
            {
                RetireResolver(resolver);
                resolver=null;
                ResolverRemoves++;
            }
            else ResolverUpdates++;

            if(adding) owner.AddConnection(from,to);
            else owner.RemoveConnection(from,to);
            if(resolver==null)
            {
                input.SnapshotSource=sources[0];
                sources[0].Sent=false;
                MarkSnapshot(SnapshotSourceRank(input.SnapshotSource));
            }
            else
            {
                input.SnapshotSource=null;
                resolver.Read=sources.ToArray();
                resolver.Choices=new bool[sources.Count-1];
                resolver.Previous=new uint[sources.Count];
                resolver.Reusable=false;
                if(indexed) SetResolverActive(resolver,true);
                QueueResolver(resolver);
            }
            AdjustChoices(input.Resolver,adding ? 1 : -1);
            snapshotAdvance=new PcgAdvance(drawTotal);
            MarkSnapshot(input.Consumer);
            Mixed=null;
            LocalChanges++;
            EditFallback=null;
            return true;
        }

        internal bool TryWire(SimChip chip,PinAddress from,PinAddress to,bool adding)
        {
            bool Reject(string reason) { EditFallback=reason; return false; }
            if(LocalEnabled && snapshot && !OrderedExtension && single==null)
            {
                var input=chip.GetSimPinFromAddressWithChip(to).pin;
                var output=chip.GetSimPinFromAddressWithChip(from).pin;
                LastRouteRanks=LastRouteVisits=0;
                int writer=SnapshotSourceRank(output);
                bool WritesOutput(Op candidate) => candidate?.Chip==output.parentChip &&
                    (output.parentChip==root && output.isInput && candidate.Write==root.InputPins ||
                     Array.IndexOf(candidate.Write,output)>=0);
                if((uint)writer>=SnapshotLimit || !WritesOutput(SnapshotAt(writer)))
                    writer=Array.FindIndex(code,WritesOutput);
                if(output.isInput==(output.parentChip==chip) && input.isInput==(input.parentChip!=chip) &&
                    input.numInputConnections>=(adding?0:1) && (uint)writer<SnapshotLimit &&
                    SnapshotAt(input.Consumer).Chip==input.parentChip &&
                    (adding || output.ConnectedTargetPins.Contains(input)))
                {
                    if(input.numInputConnections>(adding?0:1))
                        return EditSnapshotConflict(chip,input,output,from,to,writer,adding) || Reject("snapshot conflict");
                    var producerOp=SnapshotAt(writer);
                    if(adding && !SnapshotAt(input.Consumer).Stage && !producerOp.Stage && writer>=input.Consumer &&
                        !ReorderSnapshotRoutes(writer,input.Consumer)) return Reject("snapshot route order");
                    writer=producerOp.Rank;
                    if(adding) chip.AddConnection(from,to);
                    else chip.RemoveConnection(from,to);
                    input.SnapshotSource=adding ? output : null;
                    output.Sent=false;
                    MarkSnapshot(input.Consumer);
                    MarkSnapshot(writer);
                    Mixed=null;
                    LocalChanges++;
                    EditFallback=null;
                    return true;
                }
            }
            if(!LocalEnabled || snapshot || Graph==null || chip!=root ||
               codeCount<2 || !code[0].Boundary || OrderedExtension)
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
                // In a previously verified topological schedule a forward
                // edge cannot close a cycle. Keep both adjacency rows current.
                bool forward=BranchWires && wireOrder!=WireOrder.Unknown && producer.Rank<consumer.Rank;
                Graph.Edit(producer.GraphId,consumer.GraphId,adding,forward);
                Components=Graph.Count;
            }
            // A transition to or from multiple drivers changes the scheduled
            // delivery set. Existing logic blocks, RAM and pin objects survive.
            if(before>1 || target.numInputConnections>1) RefreshConflictDrivers();
            if(self || order!=null)
            {
                // Recreate the ordering preview, keeping existing operation IDs
                // and queued timers. No stale shared pin crosses a new loop.
                DetachSignals();
                aliases.Clear();
                if(timerRanks==null) timerRanks=Enumerable.Range(0,codeCount).ToArray();
                root.Template=null;
                order=new LocalOrder(this);
            }
            TrackStableWire(source,target,producer,consumer,adding);
            Mixed=null;
            LocalChanges++;
            EditFallback=null;
            return true;
        }
    }
}
