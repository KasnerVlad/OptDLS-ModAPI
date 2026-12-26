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

        // A numeric pin slot is an address, not an execution order. A
        // nested insertion may lie between two already allocated slots.
        // Index just the conflicting pins by hierarchy in this case.
        sealed class ChoiceIndex
        {
            sealed class Node
            {
                internal ResolverOp Op;
                internal Node Left,Right;
                internal int Height,Total;
            }
            Node root;
            static int Height(Node n) => n?.Height??0;
            static int Sum(Node n) => n?.Total??0;
            static Node Update(Node node)
            {
                node.Height=1+Math.Max(Height(node.Left),Height(node.Right));
                node.Total=Sum(node.Left)+node.Op.Choices.Length+Sum(node.Right);
                return node;
            }
            static Node Rotate(Node node,bool left)
            {
                var top=left ? node.Right : node.Left;
                if(left) { node.Right=top.Left; top.Left=Update(node); }
                else { node.Left=top.Right; top.Right=Update(node); }
                return Update(top);
            }
            static Node Balance(Node node)
            {
                int delta=Height(node.Right)-Height(node.Left);
                if(delta>1)
                {
                    if(Height(node.Right.Left)>Height(node.Right.Right)) node.Right=Rotate(node.Right,false);
                    return Rotate(node,true);
                }
                if(delta< -1)
                {
                    if(Height(node.Left.Right)>Height(node.Left.Left)) node.Left=Rotate(node.Left,true);
                    return Rotate(node,false);
                }
                return Update(node);
            }
            static Node Change(Node node,ResolverOp op,bool remove)
            {
                if(node==null)
                {
                    if(remove) throw new InvalidOperationException("Missing resolver order");
                    return Update(new Node{Op=op});
                }
                int compare=PinOrder(op.Resolve,node.Op.Resolve);
                if(compare<0) node.Left=Change(node.Left,op,remove);
                else if(compare>0) node.Right=Change(node.Right,op,remove);
                else if(!remove) node.Op=op;
                else
                {
                    if(node.Left==null) return node.Right;
                    if(node.Right==null) return node.Left;
                    var successor=node.Right;
                    while(successor.Left!=null) successor=successor.Left;
                    node.Op=successor.Op;
                    node.Right=Change(node.Right,successor.Op,true);
                }
                return Balance(node);
            }
            internal void Set(ResolverOp op,bool remove=false) => root=Change(root,op,remove);
            internal ResolverOp Predecessor(SimPin pin,out int draws)
            {
                draws=0;
                ResolverOp previous=null;
                for(var n=root;n!=null;)
                {
                    if(PinOrder(pin,n.Op.Resolve)<=0) n=n.Left;
                    else
                    {
                        draws+=Sum(n.Left)+n.Op.Choices.Length;
                        previous=n.Op;
                        n=n.Right;
                    }
                }
                return previous;
            }
        }

        static int OwnerOrder(SimChip a,SimChip b)
        {
            if(a==b) return 0;
            static int Depth(SimChip c)
            {
                int n=0;
                while(c.Parent!=null) { n++; c=c.Parent; }
                return n;
            }
            int delta=Depth(a)-Depth(b);
            for(int i=0;i<delta;i++) a=a.Parent;
            for(int i=0;i>delta;i--) b=b.Parent;
            if(a==b) return delta;
            while(a.Parent!=b.Parent) { a=a.Parent; b=b.Parent; }
            return a.CreationIndex.CompareTo(b.CreationIndex);
        }

        static int PinOrder(SimPin a,SimPin b)
        {
            if(a==b) return 0;
            if(a.parentChip!=b.parentChip) return OwnerOrder(a.parentChip,b.parentChip);
            if(a.isInput!=b.isInput) return a.isInput ? -1 : 1;
            var pins=a.isInput ? a.parentChip.InputPins : a.parentChip.OutputPins;
            return Array.IndexOf(pins,a).CompareTo(Array.IndexOf(pins,b));
        }

        ChoiceIndex choiceIndex;
        void EnableHierarchyOrder()
        {
            if(choiceIndex!=null) return;
            choiceIndex=new ChoiceIndex();
            for(var op=firstResolver;op!=null;op=op.NextPin) choiceIndex.Set(op);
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
            if(tail==null) firstStage=Array.FindIndex(code.Initial,op=>op.Stage);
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

        // A nested insertion can precede a sibling even when its operation
        // was allocated at the tail. PCG follows the hierarchy in this case.
        void RemapResolverSlots()
        {
            bool hierarchy=choiceIndex!=null;
            if(!splitResolvers) return;
            pinCapacity=0;
            snapshotOrdinal=0;
            void Assign(SimChip chip)
            {
                chip.SnapshotOrdinal=snapshotOrdinal++;
                foreach(var p in chip.InputPins) p.Resolver=pinCapacity++;
                foreach(var p in chip.OutputPins) p.Resolver=pinCapacity++;
                if(hierarchy && SnapshotAt(chip.Entry).Boundary)
                    foreach(var child in chip.SubChips) Assign(child);
            }
            if(hierarchy) Assign(root);
            else foreach(var op in SnapshotOperations().Where(o=>!o.ExitBoundary)
                .OrderBy(o=>o.Chip.SnapshotOrdinal)) Assign(op.Chip);
            var queue=new Tree64(current.Layout);
            resolverQueue.Dispose();
            resolverQueue=queue;
            extraBarrier=null;
            if(tail!=null)
            {
                while(!tail.Resolvers.Empty) tail.Resolvers.TakeChunk(tail.Resolvers.FirstChunk());
                tail.Heads.Clear();
            }
            InitializeResolverSlots();
            if(hierarchy) choiceIndex=new ChoiceIndex();
            if(hierarchy && firstResolver!=null)
            {
                var ordered=new List<ResolverOp>(slotCount);
                for(var op=firstResolver;op!=null;op=op.NextPin) ordered.Add(op);
                ordered.Sort((x,y)=>x.Resolve.Resolver.CompareTo(y.Resolve.Resolver));
                firstResolver=ordered[0];
                for(int i=0;i<ordered.Count;i++)
                {
                    var op=ordered[i];
                    op.PrevPin=i==0 ? null : ordered[i-1];
                    op.NextPin=i+1==ordered.Count ? null : ordered[i+1];
                    Array.Sort(op.Read,(x,y)=>x.Resolver.CompareTo(y.Resolver));
                    op.Reusable=false;
                    if(indexed) SetResolverActive(op,true);
                }
            }
            for(var op=firstResolver;op!=null;op=op.NextPin)
            {
                RegisterResolver(op);
                AdjustChoices(op.Resolve.Resolver,op.Choices.Length);
                RememberResolver(op);
                op.Pending=false;
                op.NextResolver=op.PrevResolver=null;
                QueueResolver(op);
            }
            snapshotAdvance=new PcgAdvance(drawTotal);
        }

        void BindResolverSlots()
        {
            indexed=SparseBuses && EventBuses && Simulator.FastConflicts && noCallbacks && Advance;
            // Build the order index while opening nested graphs. The first
            // nested edit then has no global conflict scan to perform.
            if(snapshotOrdinal>root.SubChips.Length+1) EnableHierarchyOrder();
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
            if(choiceIndex!=null || width==1 || drawTotal==0) return;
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
        ResolverOp PrecedingResolver(SimPin pin)
        {
            if(choiceIndex!=null) return choiceIndex.Predecessor(pin,out _);
            int draws=DrawsBefore(pin.Resolver);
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
            if(journal!=null) RememberResolver(op);
            int slot=op.Resolve.Resolver;
            choiceIndex?.Set(op,true);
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
            if(choiceIndex!=null)
            {
                if(ResolverAt(slot) is { } op) choiceIndex.Set(op);
                return;
            }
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
            int draws;
            if(choiceIndex==null) draws=DrawsBefore(op.Resolve.Resolver);
            else choiceIndex.Predecessor(op.Resolve,out draws);
            op.ChoicePrefix=new PcgAdvance(draws);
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
            if(journal!=null) RememberResolver(op);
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
            if(journal!=null) RememberResolver(op);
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
                RememberResolver(op);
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
