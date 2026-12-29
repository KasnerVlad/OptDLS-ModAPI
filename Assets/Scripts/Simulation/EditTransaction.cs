using System;
using System.Collections.Generic;
using System.Threading;
using DLS.Description;

namespace DLS.Simulation
{
    // Numeric addresses belong to the editor. A new placement, pin or edge
    // at the same address gets a distinct lifetime in the running graph.
    internal static class EditGeneration
    {
        static long last;
        internal static long Next()
        {
            long value=Interlocked.Increment(ref last);
            if(value<=0) throw new OverflowException("Simulation generation exhausted");
            return value;
        }
    }

    public partial class SimChip
    {
        internal readonly long Generation=EditGeneration.Next();
        internal SimChip Parent;
        internal bool IsRetired(HashSet<SimChip> staged)
        {
            for(var node=this;node!=null;node=node.Parent)
                if(node.Retired || staged.Contains(node)) return true;
            return false;
        }

        // The structural arrays use copy-on-write. Only configuration writes
        // into an existing state array, so retain its contents separately.
        internal readonly struct SavedNode
        {
            readonly Definition template;
            readonly Region region;
            readonly SimChip[] children;
            readonly SimPin[] inputs, outputs;
            readonly int connected,ready,index,creation;
            readonly bool retired;
            internal SavedNode(SimChip node)
            {
                template=node.Template;
                region=node.Region;
                children=node.SubChips;
                inputs=node.InputPins;
                outputs=node.OutputPins;
                connected=node.numConnectedInputs;
                ready=node.numInputsReady;
                index=node.nextIndex;
                creation=node.CreationIndex;
                retired=node.Retired;
            }
            internal void Restore(SimChip node)
            {
                node.Template=template;
                node.Region=region;
                node.SubChips=children;
                node.InputPins=inputs;
                node.OutputPins=outputs;
                node.numConnectedInputs=connected;
                node.numInputsReady=ready;
                node.nextIndex=index;
                node.CreationIndex=creation;
                node.Retired=retired;
                node.childMap=null;
                node.pinMap=null;
                node.batchChildren=node.removedChildren=false;
                node.appended?.Clear();
                foreach(var child in children) child.Retired=false;
            }
        }

        internal void RestoreConfig(uint[] original,uint[] data,int address)
        {
            InternalState=original;
            if(data!=null) data.CopyTo(original,0);
            LastReadAddress=address;
        }
    }

    public partial class SimPin
    {
        internal readonly long Generation=EditGeneration.Next();
        // Most inputs have a single driver. Keep duplicates for conflicts,
        // including identical parallel edges at a hierarchy boundary.
        internal object Sources;
        internal void AddSource(SimPin source)
        {
            if(Sources==null) Sources=source;
            else if(Sources is SimPin first) Sources=new List<SimPin> { first,source };
            else ((List<SimPin>)Sources).Add(source);
        }
        internal void RemoveSource(SimPin source)
        {
            if(Sources==source) Sources=null;
            else if(Sources is List<SimPin> many && many.Remove(source))
            {
                if(many.Count==1) Sources=many[0];
            }
            else throw new InvalidOperationException("Missing reverse wire");
        }
        internal void CollectSources(ICollection<SimPin> result)
        {
            if(Sources is SimPin first) result.Add(first);
            else if(Sources is List<SimPin> many)
                foreach(var pin in many) result.Add(pin);
        }

        // Materialize edge identities only for observed fan-outs. The edge
        // index alone is not an identity when two wires have equal endpoints.
        internal long[] EdgeGenerations;
        internal long EdgeGeneration(int index)
        {
            if(EdgeGenerations==null)
            {
                var ids=new long[ConnectedTargetPins.Length];
                for(int i=0;i<ids.Length;i++) ids[i]=EditGeneration.Next();
                EdgeGenerations=ids;
            }
            return EdgeGenerations[index];
        }

        internal void EditEdge(int position,bool insert)
        {
            if(EdgeGenerations==null) return;
            var before=EdgeGenerations;
            var after=new long[before.Length+(insert ? 1 : -1)];
            Array.Copy(before,after,position);
            if(insert) after[position]=EditGeneration.Next();
            else Array.Copy(before,position+1,after,position,after.Length-position);
            EdgeGenerations=after;
        }
    }

    // Only the worker mutates a running graph. Readers see its last published
    // view until commit. Journal the first write per object, not per command.
    internal sealed class EditTransaction : IDisposable
    {
        [ThreadStatic] static EditTransaction cached;
        [ThreadStatic] internal static EditTransaction Current;
        readonly Dictionary<SimChip,SimChip.SavedNode> nodes=new();
        readonly Dictionary<SimChip,(uint[] state,uint[] copy,int address)> configs=new();
        readonly Dictionary<SimPin,PinStateImage> pins=new();
        readonly EventPlan.EditSchedule schedule=new();
        EventPlan original;
        bool order,dirty;
        long revision;
        internal bool Changed => nodes.Count!=0 || pins.Count!=0;

        readonly struct PinStateImage
        {
            readonly SimPin[] targets;
            readonly long[] edges;
            readonly object sources;
            readonly SimPin driver,source;
            readonly int count,received,latest,owner;
            readonly long frame;
            readonly uint state;
            readonly bool sent,through;
            internal PinStateImage(SimPin p)
            {
                targets=p.ConnectedTargetPins;
                edges=p.EdgeGenerations;
                sources=p.Sources is List<SimPin> many ? new List<SimPin>(many) : p.Sources;
                driver=p.Driver;
                source=p.SnapshotSource;
                count=p.numInputConnections;
                received=p.numInputsReceivedThisFrame;
                latest=p.latestSourceID;
                owner=p.latestSourceParentChipID;
                frame=p.lastUpdatedFrameIndex;
                state=p.State;
                sent=p.Sent;
                through=p.Through;
            }
            internal void Restore(SimPin p)
            {
                p.ConnectedTargetPins=targets;
                p.EdgeGenerations=edges;
                p.Sources=sources;
                p.Driver=driver;
                p.SnapshotSource=source;
                p.numInputConnections=count;
                p.numInputsReceivedThisFrame=received;
                p.latestSourceID=latest;
                p.latestSourceParentChipID=owner;
                p.lastUpdatedFrameIndex=frame;
                p.State=state;
                p.Sent=sent;
                p.Through=through;
            }
        }

        internal static EditTransaction Begin(bool wasDirty)
        {
            if(Current!=null) throw new InvalidOperationException("Reentrant simulation edit");
            var tx=cached??=new EditTransaction();
            tx.original=Simulator.Plan;
            tx.order=Simulator.needsOrderPass;
            tx.dirty=wasDirty;
            tx.revision=Simulator.Revision;
            tx.original?.BeginScheduleEdit(tx.schedule);
            Current=tx;
            return tx;
        }

        internal void Save(SimChip node)
        {
            if(!nodes.ContainsKey(node)) nodes.Add(node,new SimChip.SavedNode(node));
        }
        internal void Save(SimPin pin)
        {
            if(!pins.ContainsKey(pin)) pins.Add(pin,new PinStateImage(pin));
        }
        internal void SaveConfig(SimChip owner)
        {
            Save(owner);
            if(configs.ContainsKey(owner)) return;
            var state=owner.InternalState;
            configs.Add(owner,(state,owner.ChipType==ChipType.Rom_256x16 ? null : (uint[])state.Clone(),owner.LastReadAddress));
        }
        internal void CheckRevision()
        {
            if(revision!=Simulator.Revision) throw new InvalidOperationException("Stale simulation edit");
        }
        internal void Rollback()
        {
            if(!Changed) return;
            Current=null;
            foreach(var pair in nodes) pair.Value.Restore(pair.Key);
            foreach(var pair in pins) pair.Value.Restore(pair.Key);
            foreach(var pair in configs)
            {
                var data=pair.Value;
                pair.Key.RestoreConfig(data.state,data.copy,data.address);
            }
            Simulator.RecoverEdit(original,order,dirty);
        }
        public void Dispose()
        {
            Current=null;
            original?.EndScheduleEdit();
            original=null;
            nodes.Clear();
            pins.Clear();
            configs.Clear();
            schedule.Clear();
        }
    }

    internal sealed partial class EventPlan
    {
        internal sealed class EditSchedule
        {
            internal readonly Dictionary<(SimChip owner,bool exit),(bool now,bool later,long due)> work=new();
            internal readonly Dictionary<SimPin,bool> pending=new();
            internal (MixedPlan plan,SimPin source,SimPin target) detached;
            internal uint[] external;
            internal bool captured;
            internal bool moved;
            internal void Clear()
            {
                work.Clear();
                pending.Clear();
                detached=default;
                external=null;
                captured=moved=false;
            }
        }

        EditSchedule journal;
        internal void BeginScheduleEdit(EditSchedule target)
        {
            // Even a stable-order wire edit may replace the target array.
            // Use the live-pin executor until the next ordered compilation.
            FlushFeedback();
            feedback=null;
            routes=null;
            journal=target;
            journal.external=external;
        }
        internal void EndScheduleEdit() => journal=null;

        // A pending ordered pass consumes the previous tick's deliveries.
        // Until that tick actually starts, even while paused, every surviving
        // timer and queue mark must still name its original owner.
        internal void PublishOrderedWork()
        {
            if(snapshot || journal==null || !journal.moved) return;
            foreach(var pair in journal.work)
            {
                var (owner,exit)=pair.Key;
                int rank=exit ? owner.Exit : owner.Entry;
                if((uint)rank>=codeCount || code[rank].Chip!=owner || code[rank].ExitBoundary!=exit) continue;
                var (now,later,due)=pair.Value;
                if(now) current.Mark(rank);
                if(later) next.Mark(rank);
                if(due>=0) calendar.Schedule(code[rank].TimerId,due);
            }
        }

        (bool now,bool later,long due) Scheduled(Op op)
        {
            int rank=op.Rank;
            if(!snapshot || rank<code.Length)
                return (current.Contains(rank),next.Contains(rank),calendar.Deadline(op.TimerId));
            int slot=rank-tail.Start;
            return ((op.Stage ? tail.Stages : tail.Routes).Contains(slot),
                    tail.Later.Contains(slot),tail.Timers.Deadline(slot));
        }

        void RememberWork(Op op)
        {
            if(journal==null || journal.captured || op==null || op.Resolve!=null) return;
            var key=(op.Chip,op.ExitBoundary);
            if(!journal.work.ContainsKey(key)) journal.work.Add(key,Scheduled(op));
        }
        void RememberResolver(ResolverOp op) => journal?.pending.TryAdd(op.Resolve,op.Pending);

        // Whole-queue operations need only the live membership and deadlines.
        // Ordinary edits save individual changed ranks instead.
        void BeforeQueueReset()
        {
            if(journal==null || journal.captured) return;
            if(snapshot)
            {
                foreach(var op in SnapshotOperations()) RememberWork(op);
                for(var op=firstResolver;op!=null;op=op.NextPin) RememberResolver(op);
            }
            else
            {
                void SaveMarks(DLS.Kernel.Tree64 tree)
                {
                    for(int rank=tree.FirstRank();rank>=0;rank=tree.FirstAtOrAfter(rank+1))
                        RememberWork(code[rank]);
                }
                SaveMarks(current);
                SaveMarks(next);
                for(int i=0;i<calendar.Count;i++)
                {
                    int id=calendar.ActiveId(i);
                    RememberWork(code[timerRanks==null ? id : timerRanks[id]]);
                }
            }
            journal.captured=true;
        }

#if SIM_TEST || UNITY_EDITOR
        internal long TimerDue(SimChip chip) => Scheduled(SnapshotAt(chip.Entry)).due;
        internal Func<bool> CheckpointWork()
        {
            var expected=new Dictionary<(SimChip,bool),(bool,bool,long)>();
            var resolvers=new Dictionary<SimPin,bool>();
            foreach(var op in snapshot ? SnapshotOperations() : ActiveCode)
                if(op.Resolve==null) expected.Add((op.Chip,op.ExitBoundary),Scheduled(op));
            for(var op=firstResolver;op!=null;op=op.NextPin) resolvers.Add(op.Resolve,op.Pending);
            return () =>
            {
                var plan=Simulator.Plan;
                int count=0;
                foreach(var op in plan.snapshot ? plan.SnapshotOperations() : plan.ActiveCode)
                {
                    if(op.Resolve!=null) continue;
                    if(!expected.TryGetValue((op.Chip,op.ExitBoundary),out var entry) || plan.Scheduled(op)!=entry)
                        return false;
                    count++;
                }
                if(count!=expected.Count) return false;
                count=0;
                for(var op=plan.firstResolver;op!=null;op=op.NextPin)
                {
                    if(!resolvers.TryGetValue(op.Resolve,out bool pending) || pending!=op.Pending) return false;
                    count++;
                }
                return count==resolvers.Count;
            };
        }
#endif

        // Only exceptional recovery reconstructs the derived operation index.
        // Restore pending work by instance and boundary, never by a recycled
        // physical rank. No tick or extension is executed during recovery.
        internal EventPlan Recover()
        {
            BeforeQueueReset();
            if(snapshot) for(var op=firstResolver;op!=null;op=op.NextPin) RememberResolver(op);
            var sent=new HashSet<SimPin>();
            void Record(SimChip c)
            {
                foreach(var p in c.InputPins) if(p.Sent) sent.Add(p);
                foreach(var p in c.OutputPins) if(p.Sent) sent.Add(p);
                foreach(var child in c.SubChips) Record(child);
            }
            Record(root);
            DetachSignals();
            var plan=new EventPlan(root,snapshot,editableRoot:!CollapsedRoot);
            try
            {
                foreach(var pin in sent) pin.Sent=true;
                plan.period=period;
                plan.lastKeys=lastKeys;
                plan.external=journal.external;
                plan.current.MarkPrefix(0);
                foreach(var op in plan.ActiveCode)
                {
                    if(op.Resolve!=null || !journal.work.TryGetValue((op.Chip,op.ExitBoundary),out var entry)) continue;
                    if(entry.now) plan.current.Mark(op.Rank);
                    if(entry.later) plan.next.Mark(op.Rank);
                    if(entry.due>=0) plan.calendar.Schedule(op.TimerId,entry.due);
                }
                for(var op=plan.firstResolver;op!=null;op=op.NextPin)
                {
                    bool required=journal.pending.GetValueOrDefault(op.Resolve);
                    if(op.Pending && !required) plan.UnqueueResolver(op);
                    if(!op.Pending && required) plan.QueueResolver(op);
                }
                root.IndexView();
                return plan;
            }
            catch { plan.Dispose(); throw; }
        }
    }
}
