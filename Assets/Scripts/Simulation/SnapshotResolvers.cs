using System;
using System.Linq;
using System.Collections.Generic;
using DLS.Kernel;

namespace DLS.Simulation
{
    internal sealed partial class EventPlan
    {
        // An editable Snapshot has two orders. The target's pin slot gives
        // the draw order. Its consumer gives the execution order. Neither
        // inserting nor retiring a resolver shifts an ordinary operation.
        sealed class ResolverOp : Op
        {
            internal ResolverOp NextPin, PrevPin, NextActive, PrevActive, NextResolver, PrevResolver;
            internal long PrefixRevision;
            internal bool Active;
        }

        readonly bool splitResolvers;
        int pinCapacity, firstStage, queuedResolvers;
        Tree64 resolverQueue;
        ResolverOp[] pendingHeads;
        ResolverOp[][] resolverPages;
        ResolverOp firstResolver, activeHead;
        int slotCount;
        int ConflictCount => slotCount+conflicts.Count;
        int[] drawSums;
        // Extra pin ordinals follow the original traversal. Keep only
        // nonzero Fenwick nodes outside the immutable opening range.
        readonly Dictionary<int,int> extraSums=new();
        readonly Dictionary<int,ResolverOp> extraResolvers=new();
        int drawTotal;
        // Negative slots precede every child in Snapshot traversal. Inputs
        // are sources only. Outputs own a sparse Fenwick tree so adding a
        // port never renumbers children or replaces the pending queue.
        const int RootSpan=1<<30;
        int rootDraws;
        long choiceRevision;
        internal int LastChoiceWrites { get; private set; }
        internal bool SeparateResolvers => splitResolvers;

        void InitializeResolverSlots()
        {
            for(int i=0;i<root.InputPins.Length;i++) root.InputPins[i].Resolver=int.MinValue+i;
            for(int i=0;i<root.OutputPins.Length;i++) root.OutputPins[i].Resolver=-RootSpan+i;
            if(tail==null) firstStage=Array.FindIndex(code,op=>op.Stage);
            pendingHeads=new ResolverOp[code.Length];
            resolverPages=new ResolverOp[(pinCapacity+63)>>6][];
            drawSums=new int[pinCapacity+1];
            extraSums.Clear();
            extraResolvers.Clear();
            rootDraws=drawTotal=0;
            queuedResolvers=0;
        }

        void AppendRootSlot(SimPin pin)
        {
            if(!splitResolvers || pin==null) return;
            var pins=pin.isInput ? root.InputPins : root.OutputPins;
            int start=pin.isInput ? int.MinValue : -RootSpan;
            int slot=pins.Length==1 ? start : pins[^2].Resolver+1;
            if(slot==start+RootSpan) RemapResolverSlots();
            else pin.Resolver=slot;
        }

        // Compact only on ordinal exhaustion, never on ordinary port edits.
        void RemapResolverSlots()
        {
            if(!splitResolvers) return;
            pinCapacity=0;
            snapshotOrdinal=0;
            foreach(var op in SnapshotOperations().Where(o=>!o.ExitBoundary)
                .OrderBy(o=>o.Chip.SnapshotOrdinal))
            {
                op.Chip.SnapshotOrdinal=snapshotOrdinal++;
                foreach(var p in op.Chip.InputPins) p.Resolver=pinCapacity++;
                foreach(var p in op.Chip.OutputPins) p.Resolver=pinCapacity++;
            }
            var queue=new Tree64(current.Layout);
            resolverQueue.Dispose();
            resolverQueue=queue;
            extraBarrier=null;
            if(tail!=null)
            {
                while(!tail.Resolvers.Empty) tail.Resolvers.TakeChunk(tail.Resolvers.FirstChunk());
                Array.Clear(tail.Heads,0,tail.Heads.Length);
            }
            InitializeResolverSlots();
            for(var op=firstResolver;op!=null;op=op.NextPin)
            {
                RegisterResolver(op);
                AdjustChoices(op.Resolve.Resolver,op.Choices.Length);
                op.Pending=false;
                op.NextResolver=op.PrevResolver=null;
                QueueResolver(op);
            }
            snapshotAdvance=new PcgAdvance(drawTotal);
        }

        void BindResolverSlots()
        {
            indexed=SparseBuses && EventBuses && Simulator.FastConflicts && noCallbacks && Advance;
            ResolverOp previous=null;
            foreach(ResolverOp op in conflicts)
            {
                InsertResolver(op,previous);
                previous=op;
                if(indexed) SetResolverActive(op,true);
                AdjustChoices(op.Resolve.Resolver,op.Choices.Length);
            }
            conflicts.Clear();
            conflicts.TrimExcess();
            snapshotAdvance=new PcgAdvance(drawTotal);
            if(indexed) for(var op=firstResolver;op!=null;op=op.NextPin) RefreshPrefix(op);
        }

        ResolverOp ResolverAt(int slot) => (uint)slot<drawSums.Length-1
            ? resolverPages[slot>>6]?[slot&63] : extraResolvers.GetValueOrDefault(slot);

        int ChoiceSum(int index) => index<drawSums.Length ? drawSums[index] : extraSums.GetValueOrDefault(index);

        void AppendPin(SimPin pin)
        {
            pin.Resolver=pinCapacity++;
            int width=pinCapacity & -pinCapacity;
            if(width==1 || drawTotal==0) return;
            // A newly appended Fenwick node can span existing pins.
            int total=drawTotal-DrawsBefore(pinCapacity-width);
            if(total!=0) extraSums[pinCapacity]=total;
        }

        void RegisterResolver(ResolverOp op)
        {
            int slot=op.Resolve.Resolver;
            if((uint)slot>=drawSums.Length-1)
            {
                extraResolvers.Add(slot,op);
                return;
            }
            var page=resolverPages[slot>>6] ??= new ResolverOp[64];
            page[slot&63]=op;
        }

        // A nonempty slot always consumes at least one draw. Find the
        // previous occupied slot by selecting the last draw before this pin.
        ResolverOp PrecedingResolver(int slot)
        {
            int draws=DrawsBefore(slot);
            if(draws==0) return null;
            if(draws<=rootDraws)
            {
                int index=0;
                for(int bit=RootSpan>>1;bit>0;bit>>=1)
                {
                    int candidate=index+bit;
                    int value=extraSums.GetValueOrDefault(-candidate);
                    if(value>=draws) continue;
                    draws-=value;
                    index=candidate;
                }
                return ResolverAt(index-RootSpan);
            }
            draws-=rootDraws;
            int step=1, pos=0;
            while(step<=pinCapacity/2) step<<=1;
            for(;step>0;step>>=1)
            {
                int next=pos+step;
                if(next>pinCapacity) continue;
                int value=ChoiceSum(next);
                if(value>=draws) continue;
                draws-=value;
                pos=next;
            }
            return ResolverAt(pos);
        }

        void InsertResolver(ResolverOp op,ResolverOp prev)
        {
            RegisterResolver(op);
            op.PrevPin=prev;
            op.NextPin=prev==null ? firstResolver : prev.NextPin;
            if(op.NextPin!=null) op.NextPin.PrevPin=op;
            if(prev==null) firstResolver=op; else prev.NextPin=op;
            slotCount++;
        }

        // Active order is independent of pin order. Neither list shifts
        // unrelated entries on a change at the beginning of the schedule.
        void SetResolverActive(ResolverOp op,bool active)
        {
            if(op.Active==active) return;
            op.Active=active;
            if(active)
            {
                op.NextActive=activeHead;
                if(activeHead!=null) activeHead.PrevActive=op;
                activeHead=op;
                resolverCount++;
            }
            else
            {
                if(op.PrevActive==null) activeHead=op.NextActive;
                else op.PrevActive.NextActive=op.NextActive;
                if(op.NextActive!=null) op.NextActive.PrevActive=op.PrevActive;
                op.NextActive=op.PrevActive=null;
                resolverCount--;
            }
        }

        void RetireResolver(ResolverOp op)
        {
            int slot=op.Resolve.Resolver;
            if(op.Pending) UnqueueResolver(op);
            SetResolverActive(op,false);
            if(op.PrevPin==null) firstResolver=op.NextPin;
            else op.PrevPin.NextPin=op.NextPin;
            if(op.NextPin!=null) op.NextPin.PrevPin=op.PrevPin;
            if((uint)slot<drawSums.Length-1) resolverPages[slot>>6][slot&63]=null;
            else extraResolvers.Remove(slot);
            slotCount--;
        }

        // Fenwick sums avoid rewriting the PCG prefix of every later bus.
        // Recompute a cached affine jump only when the bus actually runs.
        void AdjustChoices(int slot,int delta)
        {
            if(slot < -RootSpan) throw new InvalidOperationException("Root input cannot resolve drivers");
            drawTotal+=delta;
            choiceRevision++;
            LastChoiceWrites=0;
            if(slot<0)
            {
                rootDraws+=delta;
                // rootDraws is the top node. Negative keys keep these
                // partial sums disjoint from the appended child slots.
                for(int i=slot+RootSpan+1;i<RootSpan;i+=i&-i)
                {
                    int total=extraSums.GetValueOrDefault(-i)+delta;
                    if(total==0) extraSums.Remove(-i);
                    else extraSums[-i]=total;
                    LastChoiceWrites++;
                }
                return;
            }
            for(int i=slot+1;i>0 && i<=pinCapacity;i+=i&-i)
            {
                if(i<drawSums.Length) drawSums[i]+=delta;
                else
                {
                    int total=ChoiceSum(i)+delta;
                    if(total==0) extraSums.Remove(i);
                    else extraSums[i]=total;
                }
                LastChoiceWrites++;
            }
        }

#if SIM_TEST || UNITY_EDITOR
        internal Func<bool> CaptureResolverStorage()
        {
            var queue=resolverQueue;
            var sums=drawSums;
            var pages=resolverPages;
            var heads=pendingHeads;
            return ()=>queue==resolverQueue && sums==drawSums && pages==resolverPages && heads==pendingHeads;
        }
#endif

        int DrawsBefore(int slot)
        {
            if(slot<0)
            {
                int prefix=0;
                for(int i=slot+RootSpan;i>0;i-=i&-i) prefix+=extraSums.GetValueOrDefault(-i);
                return prefix;
            }
            int draws=rootDraws;
            for(int i=slot;i>0;i-=i&-i) draws+=ChoiceSum(i);
            return draws;
        }

        void RefreshPrefix(ResolverOp op)
        {
            op.ChoicePrefix=new PcgAdvance(DrawsBefore(op.Resolve.Resolver));
            op.PrefixRevision=choiceRevision;
        }

        void DrawChoices(Op op)
        {
            BusVisits++;
            for(int i=0;i<op.Choices.Length;i++) op.Choices[i]=Simulator.RandomBool();
            if(EventBuses && Simulator.FastConflicts && op.Reusable) ReusedResolutions++;
            else if(splitResolvers) QueueResolver((ResolverOp)op);
            else current.Mark(op.Rank);
        }

        int Anchor(Op op)
        {
            int rank=op.Resolve.Consumer;
            return SnapshotAt(rank).Stage ? StageBarrier : rank;
        }

        void QueueResolver(ResolverOp op)
        {
            if(op.Pending) return;
            int rank=Anchor(op);
            op.Rank=rank;
            op.Pending=true;
            op.NextResolver=ResolverHead(rank);
            if(op.NextResolver!=null) op.NextResolver.PrevResolver=op;
            ResolverHead(rank)=op;
            queuedResolvers++;
            if(rank<code.Length) resolverQueue.Mark(rank);
            else if(rank>code.Length) tail.Resolvers.Mark(rank-tail.Start);
        }

        void UnqueueResolver(ResolverOp op)
        {
            int rank=op.Rank;
            if(op.PrevResolver==null) ResolverHead(rank)=op.NextResolver;
            else op.PrevResolver.NextResolver=op.NextResolver;
            if(op.NextResolver!=null) op.NextResolver.PrevResolver=op.PrevResolver;
            op.PrevResolver=null;
            if(ResolverHead(rank)==null) ClearResolverMark(rank);
            op.Pending=false;
            op.NextResolver=null;
            queuedResolvers--;
        }

        void ClearResolverMark(int rank)
        {
            if(rank<code.Length) resolverQueue.Unmark(rank);
            else if(rank>code.Length) tail.Resolvers.Unmark(rank-tail.Start);
        }

        void DrainResolvers(bool publishing,int rank)
        {
            ClearResolverMark(rank);
            var op=ResolverHead(rank);
            ResolverHead(rank)=null;
            while(op!=null)
            {
                var following=op.NextResolver;
                op.PrevResolver=null;
                op.Pending=false;
                op.NextResolver=null;
                queuedResolvers--;
                Executed++;
                if(!Simulator.FastConflicts) op.Reusable=false;
                ResolveSnapshot(op,publishing);
                op=following;
            }
        }
    }
}
