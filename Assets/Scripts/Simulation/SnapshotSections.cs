using System;
using System.Collections.Generic;
using DLS.Description;
using DLS.Kernel;

namespace DLS.Simulation
{
    internal sealed partial class EventPlan
    {
        // Ranks in the original plan never move on a section edit. Appended
        // operations have their own rank space, readiness trees and deadlines.
        // Merge by phase first: all routes precede all device evaluations.
        sealed class SnapshotTail : IDisposable
        {
            internal readonly int Start;
            internal readonly List<Op[]> Pages=new();
            internal readonly Pages<uint> Generations=new();
            internal readonly Stack<int> Free=new();
            // Base ranks are never allocated again. Each rank is retired
            // once, then only enumerated when the full queue is refreshed.
            internal readonly List<int> Retired=new();
            internal readonly HashSet<Op> Keys=new(),Clocks=new(),Pulses=new(),Required=new();
            internal readonly HashSet<Region> Regions=new();
            internal Tree64 Routes,Stages,Later,Resolvers;
            internal Calendar Timers;
            internal readonly Pages<ResolverOp> Heads=new();
            internal int Used, Live;
            internal SnapshotTail(int start) => Start=start;

            internal Op this[int rank]
            {
                get { int i=rank-Start; return Pages[i>>6][i&63]; }
                set { int i=rank-Start; Pages[i>>6][i&63]=value; }
            }

            internal void Reserve(int count,bool append=false)
            {
                int need=Used+(append ? count : Math.Max(0,count-Free.Count));
                if(Routes!=null && Routes.Layout.Count>=need && Stages.Layout.Count>=need &&
                   Later.Layout.Count>=need && Resolvers.Layout.Count>=need) return;
                int size=64;
                while(size<need) size=checked(size*2);
                var layout=new Tree64Layout(size);
                Heads.Reserve(size);
                Generations.Reserve(size);
                while(Pages.Count<size/64) Pages.Add(new Op[64]);
                if(Routes==null)
                {
                    try
                    {
                        Routes=new Tree64(layout);
                        Stages=new Tree64(layout);
                        Later=new Tree64(layout);
                        Resolvers=new Tree64(layout);
                        Timers=new Calendar(size);
                    }
                    catch
                    {
                        Dispose();
                        Routes=Stages=Later=Resolvers=null;
                        Timers=null;
                        throw;
                    }
                    return;
                }
                Timers.Grow(size);
                Stages.Grow(layout);
                Later.Grow(layout);
                Resolvers.Grow(layout);
                Routes.Grow(layout);
            }

            internal int Allocate(bool append)
            {
                int slot=append || Free.Count==0 ? Used++ : Free.Pop();
                Generations[slot]++;
                Live++;
                return Start+slot;
            }

            internal void Release(int rank)
            {
                int slot=rank-Start;
                Routes.Unmark(slot);
                Stages.Unmark(slot);
                Later.Unmark(slot);
                Timers.Schedule(slot,-1);
                this[rank]=null;
                Live--;
                if(Generations[slot]!=uint.MaxValue) Free.Push(slot);
            }

            internal void Mark(int rank)
            {
                (this[rank].Stage ? Stages : Routes).Mark(rank-Start);
            }

            internal void Track(Op op,bool add)
            {
                void Change<T>(HashSet<T> set,T item)
                {
                    if(add) set.Add(item);
                    else set.Remove(item);
                }
                if(op.RequiresTick) Change(Required,op);
                if(op.Region!=null) Change(Regions,op.Region);
                switch(op.Chip.ChipType)
                {
                    case ChipType.Clock: Change(Clocks,op); break;
                    case ChipType.Key: Change(Keys,op); break;
                    case ChipType.Pulse: Change(Pulses,op); break;
                }
            }

            public void Dispose()
            {
                Routes?.Dispose(); Stages?.Dispose(); Later?.Dispose();
                Timers?.Dispose(); Resolvers?.Dispose();
            }
        }

        SnapshotTail tail;
        int SnapshotLimit => tail==null ? code.Length : tail.Start+tail.Used;
        Op SnapshotAt(int rank) => rank<code.Length ? code[rank] : tail[rank];
        void MarkSnapshot(int rank)
        {
            if(journal!=null) RememberWork(SnapshotAt(rank));
            if(rank<code.Length) current.Mark(rank);
            else tail.Mark(rank);
        }

        void ScheduleTimer(Op op,long due)
        {
            if(op.Rank<code.Length) calendar.Schedule(op.TimerId,due);
            else
            {
                int slot=op.Rank-tail.Start;
                tail.Timers.Schedule(slot,due,tail.Generations[slot]);
            }
        }

        // A rank at code.Length is the stage barrier of a plan that
        // originally had only routes. No actual operation has that rank.
        int StageBarrier => firstStage<0 ? code.Length : firstStage;
        ResolverOp extraBarrier;
        ref ResolverOp ResolverHead(int rank)
        {
            if(rank<code.Length) return ref pendingHeads[rank];
            if(rank==code.Length) return ref extraBarrier;
            return ref tail.Heads[rank-tail.Start];
        }

        // Take an operation from the two schedules, or service a resolver
        // before its reader. Recheck marks after each delivery.
        int TakeSectionWork(bool publishing)
        {
            int main=current.FirstRank();
            int rank=main;
            if(main<0 || main>=StageBarrier)
            {
                if(!tail.Routes.Empty) rank=tail.Start+tail.Routes.FirstRank();
                else if(main<0 && !tail.Stages.Empty) rank=tail.Start+tail.Stages.FirstRank();
            }
            if(queuedResolvers!=0)
            {
                int barrier=resolverQueue.FirstRank();
                if((barrier<0 || barrier==StageBarrier) && !tail.Resolvers.Empty)
                    barrier=tail.Start+tail.Resolvers.FirstRank();
                if(barrier<0 && extraBarrier!=null) barrier=code.Length;
                if(rank<0 || SnapshotAt(rank).Stage || barrier!=StageBarrier && barrier<=rank)
                {
                    DrainResolvers(publishing,barrier);
                    return -1;
                }
            }
            if(rank<code.Length) current.Unmark(rank);
            else (SnapshotAt(rank).Stage ? tail.Stages : tail.Routes).Unmark(rank-tail.Start);
            return rank;
        }

        bool ExtraReady => tail!=null && (!tail.Routes.Empty || !tail.Stages.Empty);

        internal int SectionOpsTouched { get; private set; }

#if SIM_TEST || UNITY_EDITOR
        internal int ExtraCapacity => tail?.Routes.Layout.Count??0;
        internal uint TimerGeneration(SimChip chip) => tail.Generations[chip.Entry-tail.Start];

        internal Func<bool> CaptureSchedule(bool checkCode=true)
        {
            var initialCode=code;
            var a=current;
            var b=next;
            var initialTimers=calendar;
            return () => Simulator.Plan==this && (!checkCode || initialCode==code) && initialTimers==calendar &&
                (current==a && next==b || current==b && next==a);
        }
#endif

        void RemoveSnapshotOp(Op op,List<Op> batch)
        {
            // Retired ranks cannot be visited by recovery. An idle rank is
            // already represented by absence from the pending-work journal.
            if(journal!=null && Scheduled(op)!=(false,false,-1L)) RememberWork(op);
            RetireCallback(op);
            // A resolver belongs to the reader. Retire it while the reader
            // still owns its queue position, including during a batch edit.
            foreach(var pin in op.Read)
            {
                if(pin.numInputConnections<2) continue;
                var resolver=ResolverAt(pin.Resolver);
                RetireResolver(resolver);
                AdjustChoices(pin.Resolver,-resolver.Choices.Length);
                SectionOpsTouched++;
            }
            int rank=op.Rank;
            if(rank<code.Length)
            {
                current.Unmark(rank);
                next.Unmark(rank);
                calendar.Schedule(op.TimerId,-1);
                tail.Retired.Add(rank);
                code[rank]=null;
                if(batch!=null) batch.Add(op);
                else
                {
                    if(op.RequiresTick) required=recurrent=Array.FindAll(required,x=>x!=op);
                    if(op.Region!=null) regions=Array.FindAll(regions,x=>x!=op.Region);
                    if(op.Chip.ChipType==ChipType.Key) keys=Array.FindAll(keys,x=>x!=op);
                    if(op.Chip.ChipType==ChipType.Clock) clocks=Array.FindAll(clocks,x=>x!=op);
                    if(op.Chip.ChipType==ChipType.Pulse) pulses=Array.FindAll(pulses,x=>x!=op);
                }
            }
            else tail.Release(rank);
            tail.Track(op,false);
            SectionOpsTouched++;
        }

        void RemoveSnapshotTree(SimChip chip,List<Op> batch=null)
        {
            var entry=SnapshotAt(chip.Entry);
            if(entry.Boundary)
            {
                foreach(var sub in chip.SubChips) RemoveSnapshotTree(sub,batch);
                RemoveSnapshotOp(SnapshotAt(chip.Exit),batch);
            }
            RemoveSnapshotOp(entry,batch);
        }

        void InsertSnapshotTree(EventPlan section)
        {
            int n=section.code.Length;
            // Opaque callbacks observe each other. Reusing an earlier hole
            // must never put an appended callback before an existing one.
            bool append=!section.noCallbacks;
            tail.Reserve(n,append);
            if(pinCapacity>int.MaxValue/2 || snapshotOrdinal>int.MaxValue/2)
                RemapResolverSlots();
            var nodes=new SimChip[section.snapshotOrdinal];
            var ranks=new int[n];
            for(int i=0;i<n;i++) ranks[i]=tail.Allocate(append);
            // The order of free slots is unrelated to the new dependency order.
            Array.Sort(ranks);
            for(int i=0;i<n;i++)
            {
                var op=section.code[i];
                int rank=ranks[i];
                tail[rank]=op;
                SetRank(op,rank);
                IndexSnapshotWriter(op);
                if(!op.ExitBoundary)
                {
                    nodes[op.Chip.SnapshotOrdinal]=op.Chip;
                    op.Chip.SnapshotOrdinal+=snapshotOrdinal;
                }
                tail.Track(op,true);
                tail.Mark(rank);
                SectionOpsTouched++;
            }
            // Traverse the added definition, not its topological rank order.
            foreach(var chip in nodes)
            {
                foreach(var p in chip.InputPins) AppendPin(p);
                foreach(var p in chip.OutputPins) AppendPin(p);
            }
            snapshotOrdinal+=section.snapshotOrdinal;
            foreach(ResolverOp resolver in section.conflicts)
            {
                int slot=resolver.Resolve.Resolver;
                InsertResolver(resolver,PrecedingResolver(resolver.Resolve));
                AdjustChoices(slot,resolver.Choices.Length);
                if(indexed) SetResolverActive(resolver,true);
                QueueResolver(resolver);
                SectionOpsTouched++;
            }
        }

        // Callback effects are observable across sibling placements. Only
        // their stage ranks participate in this permutation. Queued work
        // follows each owner, including moves across the base/tail boundary.
        void OrderCallbackStages()
        {
            var callbacks=new List<Op>();
            foreach(var op in required)
                if(op.Chip.Template?.Extension!=null) callbacks.Add(op);
            foreach(var op in tail.Required)
                if(op.Chip.Template?.Extension!=null) callbacks.Add(op);
            if(callbacks.Count<2) return;
            var ranks=new int[callbacks.Count];
            callbacks.Sort((a,b)=>OwnerOrder(a.Chip,b.Chip));
            var marks=new (bool now,bool later,long due)[callbacks.Count];
            for(int i=0;i<callbacks.Count;i++)
            {
                var op=callbacks[i];
                RememberWork(op);
                marks[i]=Scheduled(op);
                int rank=ranks[i]=op.Rank;
                if(rank<code.Length)
                {
                    current.Unmark(rank);
                    next.Unmark(rank);
                }
                else
                {
                    tail.Stages.Unmark(rank-tail.Start);
                    tail.Later.Unmark(rank-tail.Start);
                    tail.Required.Remove(op);
                }
            }
            Array.Sort(ranks);
            var main=new List<Op>();
            foreach(var op in required)
                if(op.Chip.Template?.Extension==null) main.Add(op);
            for(int i=0;i<callbacks.Count;i++)
            {
                int rank=ranks[i];
                var op=callbacks[i];
                if(rank<code.Length)
                {
                    code[rank]=op;
                    main.Add(op);
                    if(marks[i].later) next.Mark(rank);
                }
                else
                {
                    tail[rank]=op;
                    tail.Required.Add(op);
                    if(marks[i].later) tail.Later.Mark(rank-tail.Start);
                }
                SetRank(op,rank);
                IndexSnapshotWriter(op);
                if(marks[i].now) MarkSnapshot(rank);
            }
            required=recurrent=main.ToArray();
        }

        IEnumerable<Op> SnapshotOperations()
        {
            foreach(var op in code) if(op!=null) yield return op;
            if(tail==null) yield break;
            for(int i=0;i<tail.Used;i++)
                if(tail[tail.Start+i] is Op op) yield return op;
        }
    }
}
