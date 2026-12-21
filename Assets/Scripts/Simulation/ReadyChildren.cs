using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using DLS.Description;
using DLS.Kernel;

namespace DLS.Simulation
{
    internal sealed partial class EventPlan
    {
        internal static bool CompactOrder=Array.IndexOf(Environment.GetCommandLineArgs(),"-noCompactOrder")<0;
        internal static bool FuseOrderMoves=Array.IndexOf(Environment.GetCommandLineArgs(),"-noFuseOrderMoves")<0;
        internal static bool KeepOrderSlots=Array.IndexOf(Environment.GetCommandLineArgs(),"-noKeepOrderSlots")<0;
        internal static bool OrderHistory=Array.IndexOf(Environment.GetCommandLineArgs(),"-noOrderHistory")<0;
        internal static bool SparseOrder=Array.IndexOf(Environment.GetCommandLineArgs(),"-noSparseOrder")<0;
        internal static bool IndexReady=Array.IndexOf(Environment.GetCommandLineArgs(),"-scanReadyChildren")<0;
        ReadyChildren readyChildren;
#if ENABLE_MONO
        static readonly bool PrimeOrder=Array.IndexOf(Environment.GetCommandLineArgs(),"-noPrimeOrder")<0;
        static bool primedOrder;
#endif
#if SIM_TEST || UNITY_EDITOR
        internal static long PrimeTicks;
        internal long IndexedSelections;
        internal long SparsePermutations,OrderChoices,OrderCopies,OrderScans,OrderMembers,PeerStamps,RecoveredSlots;
        internal bool CheckOrderSlots() => readyChildren==null || readyChildren.CheckSlots(root.SubChips);
#endif
        internal bool CanIndexOrder(SimChip chip) => IndexReady && noCallbacks && chip==root;

        ReadyChildren GetReadyIndex(int size)
        {
            if(readyChildren==null || readyChildren.Capacity<size)
            {
                var replacement=new ReadyChildren(this,size);
                readyChildren?.Dispose();
                readyChildren=replacement;
            }
            return readyChildren;
        }

        internal ReadyChildren IndexOrder(SimChip[] children,int count)
        {
            var index=GetReadyIndex(children.Length);
            index.Build(children,count);
            return index;
        }

        // Positions belong to the unprocessed prefix, not to execution
        // ranks. Build only when repeated scans already cost two passes.
        internal sealed class ReadyChildren : IDisposable
        {
            readonly Tree64 ready,nonBus;
            readonly EventPlan owner;
            internal int Capacity => ready.Layout.Count;

            internal ReadyChildren(EventPlan owner,int size)
            {
                this.owner=owner;
                var layout=new Tree64Layout(size);
                ready=new Tree64(layout);
                try { nonBus=new Tree64(layout); }
                catch { ready.Dispose(); throw; }
            }

#if ENABLE_MONO
            // Compile sparse initialization and a full rotation once during
            // plan preparation. Only scratch slots and inline masks are used.
            internal static void Prime()
            {
                using var scratch=new ReadyChildren(null,2);
                var slots=new[]{new SimChip(),new SimChip()};
                scratch.UseSparseOrder(slots);
                scratch.InitializeSparse(slots);
                scratch.PermuteSparse(slots);
            }
#endif

            public void Dispose()
            {
                ready.Dispose();
                nonBus.Dispose();
            }

            void Add(SimChip chip,int slot)
            {
                chip.OrderPosition=slot;
                if(chip.Sim_IsReady()) ready.Mark(slot);
                if(!ChipTypeHelper.IsBusOriginType(chip.ChipType)) nonBus.Mark(slot);
            }

            internal void Build(SimChip[] children,int count)
            {
                ready.MarkPrefix(0);
                nonBus.MarkPrefix(0);
                for(int i=0;i<count;i++) Add(children[i],i);
            }

            // The previous child has fully returned, including its output
            // boundary. Only direct recipients can have changed readiness.
            internal void UpdateTargets(SimChip[] children,int count)
            {
                foreach(var pin in children[count].OutputPins)
                foreach(var target in pin.ConnectedTargetPins)
                {
                    var chip=target.parentChip;
                    int slot=chip.OrderPosition;
                    if((uint)slot>=count || children[slot]!=chip) continue;
                    if(chip.Sim_IsReady()) ready.Mark(slot);
                    else ready.Unmark(slot);
                }
            }

            int[] pending;
            readonly bool compact=CompactOrder && OrderHistory && KeepOrderSlots && FuseOrderMoves;
            // Each untouched member of a bulk move slides left by one slot.
            // Encode just the exceptions in the coordinates of the next pass.
            int shift;
            int Position(SimChip chip,int size)
            {
                int slot=chip.OrderPosition-shift;
                return slot<0 ? slot+size : slot;
            }

            int Encode(int slot,int size)
            {
                int wrap=size-shift;
                return slot>=wrap ? slot-wrap : slot+shift;
            }

            // A temporary swap into the unprocessed prefix must not write the
            // public array. Zero means the original slot, positive ranks are
            // endpoints, negative ranks are independent children. Child ranks
            // start at one. Each deferred slot is consumed exactly once.
            int[] displaced;
#if SIM_TEST || UNITY_EDITOR
            internal bool CheckSlots(SimChip[] children)
            {
                if(!compact) return true;
                // Rotation needs no index. A detached edit can change the
                // number of children before the next indexed permutation.
                if(displaced!=null)
                    foreach(int rank in displaced) if(rank!=0) return false;
                if(endpoints!=null)
                    for(int i=0;i<children.Length;i++)
                        if(Position(children[i],children.Length)!=i) return false;
                return true;
            }
#endif
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            SimChip TakeChild(SimChip[] children,int slot,out bool independent)
            {
                int rank=compact ? displaced[slot] : 0;
                independent=rank<0;
                if(rank==0) return children[slot];
                displaced[slot]=0;
                return owner.code[Math.Abs(rank)].Chip;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            void Place(SimChip[] children,int slot,SimChip chip)
            {
                if(children[slot]==chip) return;
                children[slot]=chip;
#if SIM_TEST || UNITY_EDITOR
                if(owner!=null) owner.OrderCopies++;
#endif
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            void Defer(SimChip[] children,int slot,SimChip chip,bool tracked)
            {
                if(compact) displaced[slot]=tracked ? chip.Entry : -chip.Entry;
                else Place(children,slot,chip);
            }

            // Endpoints keep a valid slot even when no longer connected.
            // Retaining them avoids a position search on a remove/add pair.
            HashSet<SimChip> endpoints;

            internal void ForgetEndpoints() => endpoints=null;

            // Only untracked children need a position history. A move puts
            // the picked slot at last, start at pick and shifts the rest
            // of [start,last] one place left. A swap has start == last.
            (int pick,int start,int last)[] moves;
            int moveCount,replayWork;
            bool refreshSlots,denseMask;

            void RecordMove(int pick,int start,int last)
            {
                if(compact || !OrderHistory || moveCount>moves.Length) return;
                if(moveCount<moves.Length) moves[moveCount]=(pick,start,last);
                moveCount++; // An incomplete history cannot be replayed.
            }

            internal void RecordRotation(int last)
            {
                if(endpoints==null) return;
                if(!OrderHistory) { ForgetEndpoints(); return; }
                endpoints.Clear();
                refreshSlots=false;
                replayWork=0;
                if(compact)
                {
                    if(++shift>last) shift=0;
                    return;
                }
                RecordMove(0,1,last);
            }

            bool TryRecover(SimChip chip,SimChip[] children,int slot)
            {
                if(!OrderHistory || moveCount>moves.Length || replayWork+moveCount>Math.Max(128,children.Length))
                    return false;
                replayWork+=moveCount;
                for(int i=0;i<moveCount;i++)
                {
                    var move=moves[i];
                    if(slot==move.pick) slot=move.last;
                    else if(slot==move.start) slot=move.pick;
                    else if(slot>move.start && slot<=move.last) slot--;
                }
                // A formerly tracked endpoint may have a more recent slot.
                // Never use a reconstructed position without its identity.
                if((uint)slot>=children.Length || children[slot]!=chip) return false;
                chip.OrderPosition=slot;
#if SIM_TEST || UNITY_EDITOR
                owner.RecoveredSlots++;
#endif
                return true;
            }

            internal void TrackEndpoint(SimChip chip)
            {
                if(endpoints==null || !endpoints.Add(chip) || refreshSlots) return;
                var children=owner.root.SubChips;
                int pos=Position(chip,children.Length);
                if((uint)pos<children.Length && children[pos]==chip) return;
                // The batch can still switch to a full permutation or drop
                // all peer wires. Only refresh positions if they are needed.
                refreshSlots=compact || !TryRecover(chip,children,pos);
                if(refreshSlots && !KeepOrderSlots) RefreshPositions(children);
            }

            void RefreshPositions(SimChip[] children)
            {
                for(int i=0;i<children.Length;i++) children[i].OrderPosition=i;
                shift=moveCount=replayWork=0;
                refreshSlots=false;
#if SIM_TEST || UNITY_EDITOR
                owner.OrderScans+=children.Length;
#endif
            }

            bool Independent(SimChip chip)
            {
                if(owner!=null && owner.code[chip.Entry].Degree!=0) return false;
                foreach(var pin in chip.OutputPins)
                foreach(var target in pin.ConnectedTargetPins)
                    if(target.isInput) return false;
                return true;
            }

            internal bool UseSparseOrder(SimChip[] children)
            {
                if(!SparseOrder || children.Length<64 || owner.peerEdges>children.Length/(KeepOrderSlots ? 2 : 4))
                {
                    ForgetEndpoints();
                    return false;
                }
                // Keep the endpoint set across short excursions above the
                // sparse threshold. The dense pass already visits every slot.
                if(owner.peerEdges>children.Length/4) return false;
                if(endpoints!=null)
                {
                    if(denseMask)
                    {
                        ready.MarkAll();
                        denseMask=false;
                    }
                    if(refreshSlots) RefreshPositions(children);
                    // Bound the work on disconnected former endpoints even
                    // after a series of edits to different regions.
                    if(endpoints.Count>children.Length/2 || endpoints.Count>4*owner.peerEdges+8)
                    {
                        int before=endpoints.Count;
                        endpoints.RemoveWhere(Independent);
                        if(endpoints.Count<before/2) endpoints.TrimExcess();
                    }
                    return true;
                }
                InitializeSparse(children);
                return true;
            }

            void InitializeSparse(SimChip[] children)
            {
                endpoints=new HashSet<SimChip>();
                refreshSlots=denseMask=false;
                if(!compact) moves??=new (int,int,int)[128];
                shift=moveCount=replayWork=0;
                for(int i=0;i<children.Length;i++)
                {
                    var chip=children[i];
                    chip.OrderPosition=i;
                    if(!Independent(chip)) endpoints.Add(chip);
                }
#if SIM_TEST || UNITY_EDITOR
                if(owner!=null) owner.OrderScans+=children.Length;
#endif
                // Each completed pass restores the full ready mask and
                // empties the reverse position index, including tail slots.
                ready.MarkAll();
                nonBus.MarkPrefix(0);
            }

            // The second tree is free in an acyclic pass. Reverse the slot
            // numbers so its minimum identifies the last remaining endpoint.
            internal void PermuteSparse(SimChip[] children)
            {
                pending??=new int[Capacity+1];
                if(compact) displaced??=new int[Capacity];
                replayWork=0;
                int end=children.Length-1;
                var reverse=nonBus;
#if SIM_TEST || UNITY_EDITOR
                if(owner!=null)
                {
                    owner.SparsePermutations++;
                    owner.OrderMembers+=endpoints.Count;
                }
#endif
                foreach(var chip in endpoints)
                {
                    int slot=Position(chip,children.Length),rank=chip.Entry;
                    reverse.Mark(end-slot);
                    pending[rank]=owner.code[rank].Degree;
                    if(pending[rank]!=0) ready.Unmark(slot);
                }
                int last=end;
                while(last>=0)
                {
                    int pick=ready.FirstRank();
                    if((uint)pick>last) throw new InvalidOperationException("No ready child in prefix");
                    var child=TakeChild(children,pick,out bool independent);
#if SIM_TEST || UNITY_EDITOR
                    if(owner!=null) owner.OrderChoices++;
#endif
                    bool endpoint=reverse.Unmark(end-pick) && !independent;
                    if(compact) child.OrderPosition=Encode(last+1,children.Length);
                    else if(endpoint) child.OrderPosition=last;
                    if(!endpoint && !reverse.Contains(end-last))
                    {
                        if(reverse.Empty)
                        {
                            // The rest is a plain rotation. All slots after
                            // pick are untouched and have no deferred writes.
                            if(last>pick)
                            {
                                RecordMove(pick,pick+1,last);
                                Array.Copy(children,pick+1,children,pick,last-pick);
#if SIM_TEST || UNITY_EDITOR
                                if(owner!=null) owner.OrderCopies+=last-pick;
#endif
                            }
                            Place(children,last,child);
                            break;
                        }
                        // The first ready slot stays ready through the run.
                        // Include the following exchange with the highest
                        // endpoint so that the slot only needs one write.
                        bool fuse=FuseOrderMoves;
                        int start=end-reverse.FirstRank()+(fuse ? 0 : 1);
                        RecordMove(pick,start,last);
                        var first=TakeChild(children,start,out bool free);
                        Defer(children,pick,first,!free);
                        Array.Copy(children,start+1,children,start,last-start);
                        Place(children,last,child);
                        if(fuse) MoveEndpoint(first,start,pick,end);
#if SIM_TEST || UNITY_EDITOR
                        if(owner!=null) owner.OrderCopies+=last-start;
#endif
                        last=start-1;
                        continue;
                    }
                    if(pick!=last)
                    {
                        var moved=TakeChild(children,last,out bool free);
                        bool tracked=reverse.Contains(end-last) && !free;
                        Defer(children,pick,moved,tracked);
                        if(!tracked || !endpoint) RecordMove(pick,last,last);
                        // Mark independent placeholders as well, so a later
                        // bulk copy can never cross a deferred slot.
                        if(compact || tracked) MoveEndpoint(moved,last,pick,end);
                    }
                    Place(children,last,child);
                    last--;
                    if(!endpoint) continue;
                    foreach(var pin in child.OutputPins)
                    foreach(var target in pin.ConnectedTargetPins)
                    {
                        if(!target.isInput) continue;
                        Stamp(target);
#if SIM_TEST || UNITY_EDITOR
                        owner.PeerStamps++;
#endif
                        if(--pending[target.Consumer]==0) ready.Mark(Position(target.parentChip,children.Length));
                    }
                }
                if(compact && ++shift==children.Length) shift=0;
            }

            void MoveEndpoint(SimChip moved,int from,int to,int end)
            {
                moved.OrderPosition=Encode(to,end+1);
                nonBus.Unmark(end-from);
                nonBus.Mark(end-to);
                if(ready.Contains(from)) return;
                ready.Mark(from);
                ready.Unmark(to);
            }

            // Only for verified forward graphs, after the event tick. Each
            // input from the root has already arrived. Every peer wire must
            // release exactly one dependency, including parallel pin pairs.
            internal bool Permute(SimChip[] children,bool stampWires)
            {
                pending??=new int[Capacity+1];
                if(compact) displaced??=new int[Capacity];
                shift=0;
                ready.MarkPrefix(0);
#if SIM_TEST || UNITY_EDITOR
                owner.OrderChoices+=children.Length;
                owner.OrderMembers+=children.Length;
#endif
                int available=0;
                for(int i=0;i<children.Length;i++)
                {
                    var child=children[i];
                    child.OrderPosition=i;
                    int rank=child.Entry;
                    pending[rank]=owner.code[rank].Degree;
                    if(pending[rank]!=0) continue;
                    ready.Mark(i);
                    available++;
                }
                bool unique=true;
                // A broken chain may have just been reconnected. Refill
                // existing storage along the traversal, but never allocate
                // speculatively or publish a partial ordering.
                var receivers=stampWires && available==1 && owner.fixedPeers?.Length==owner.peerEdges
                    ? owner.fixedPeers : null;
                int collected=0;
#if SIM_TEST || UNITY_EDITOR
                int stamped=0;
#endif
                // Slot zero is selected repeatedly while it stays ready.
                // Its temporary occupant never needs a rank lookup.
                var head=compact ? children[0] : null;
                for(int last=children.Length-1;last>=0;last--)
                {
                    int pick=ready.FirstRank();
                    if(pick<0) throw new InvalidOperationException("Forward graph has no ready child");
                    if(available!=1)
                    {
                        unique=false;
                        receivers=null;
                    }
                    available--;
                    ready.Unmark(pick);
                    var child=compact && pick==0 ? head : TakeChild(children,pick,out _);
                    child.OrderPosition=last;
                    if(pick!=last)
                    {
                        var moved=TakeChild(children,last,out _);
                        if(compact && pick==0) head=moved;
                        else Defer(children,pick,moved,true);
                        moved.OrderPosition=pick;
                        if(ready.Unmark(last)) ready.Mark(pick);
                    }
                    Place(children,last,child);
                    foreach(var pin in child.OutputPins)
                    foreach(var target in pin.ConnectedTargetPins)
                    {
                        // Stamp before testing readiness. Multiple pins on a
                        // single reader can each receive from this writer.
                        if(stampWires)
                        {
                            Stamp(target);
#if SIM_TEST || UNITY_EDITOR
                            stamped++;
#endif
                        }
                        if(!target.isInput) continue;
                        if(receivers!=null) receivers[collected++]=target;
                        if(--pending[target.Consumer]!=0) continue;
                        ready.Mark(target.parentChip.OrderPosition);
                        available++;
                    }
                }
#if SIM_TEST || UNITY_EDITOR
                owner.DenseStamps+=stamped;
#endif
                if(receivers!=null && collected==receivers.Length)
                {
                    owner.fixedPeersValid=true;
#if SIM_TEST || UNITY_EDITOR
                    owner.FixedBuilds++;
#endif
                }
                if(endpoints!=null)
                {
                    moveCount=replayWork=0;
                    refreshSlots=false;
                    denseMask=true;
                }
                return unique;
            }

            internal int Select(SimChip[] children,int last)
            {
#if SIM_TEST || UNITY_EDITOR
                owner.IndexedSelections++;
#endif
                int pick=ready.FirstRank();
                if(pick<0)
                {
                    pick=Simulator.rng.Next(0,last+1);
                    if(!nonBus.Empty)
                    {
                        pick=nonBus.FirstAtOrAfter(pick);
                        if(pick<0) pick=nonBus.FirstRank();
                    }
                }
                ready.Unmark(last);
                nonBus.Unmark(last);
                if(pick!=last)
                {
                    ready.Unmark(pick);
                    nonBus.Unmark(pick);
                    Add(children[last],pick);
                }
                return pick;
            }
        }
    }
}
