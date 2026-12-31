using System;
using System.Collections.Generic;
using DLS.Description;

namespace DLS.Simulation
{
    internal sealed partial class EventPlan
    {
        internal static bool StableWires=Array.IndexOf(Environment.GetCommandLineArgs(),"-orderedWireEdits")<0;
        internal static bool StablePorts=Array.IndexOf(Environment.GetCommandLineArgs(),"-orderedPortEdits")<0;
        internal static bool BranchWires=Array.IndexOf(Environment.GetCommandLineArgs(),"-noBranchWires")<0;
        internal static bool IndexPorts=Array.IndexOf(Environment.GetCommandLineArgs(),"-scanRootPorts")<0;
        internal static bool StampWires=Array.IndexOf(Environment.GetCommandLineArgs(),"-scanChildInputs")<0;
        internal static bool CollectFixedPeers=Array.IndexOf(Environment.GetCommandLineArgs(),"-separateFixedPeers")<0;
        internal static bool StableSections=Array.IndexOf(Environment.GetCommandLineArgs(),"-orderedSectionEdits")<0;
        internal static bool StableTimers=Array.IndexOf(Environment.GetCommandLineArgs(),"-orderedTimerEdits")<0;
        enum WireOrder { Unknown, Rotate, Fixed, Branches }
        int peerEdges;
#if SIM_TEST || UNITY_EDITOR
        internal long BranchPasses,LimitedGroups;
        internal static bool MeasureOrder;
        internal static long IndexTicks,PermuteTicks;
        internal long PortSamples,PortWrites,PortMetadata,PortBuilds;
        internal long ChildInputChecks,DenseStamps,FixedStamps,FixedBuilds;
#endif
        WireOrder wireOrder;
        enum StableEdit { None, Interface, Dependencies }
        StableEdit pendingEdit;
        bool canCheckWires;
        List<SimChip> rotatingScopes,branchScopes;
        HashSet<SimPin> nestedTargets;
        ReadyChildren nestedReady;
#if SIM_TEST || UNITY_EDITOR
        internal long NestedChecks,NestedPermutations;
#endif
        ConnectedPorts inputPorts,outputPorts;
        SimPin[] fixedPeers;
        bool fixedPeersValid;

        // Only a verified flat, single-driver plan can visit root sources in
        // arbitrary order. Keep public pin order and the ModAPI fields intact.
        sealed class ConnectedPorts
        {
            const int Small=8;
            SimPin[] all;
            Dictionary<SimPin,int> slots;
            internal SimPin[] Pins=new SimPin[Small];
            internal int Count;

            internal ConnectedPorts(SimPin[] pins) => all=pins;

            // A free port never enters the connected subset. Dense scans
            // and future compaction must still see the new public array.
            internal void Resize(SimPin[] pins) => all=pins;

            // Collect a small set during validation. Counting beyond this
            // limit avoids allocating an index for a fully connected bus.
            internal void Collect(SimPin pin)
            {
                if(Count<Small) Pins[Count]=pin;
                Count++;
            }

            // Initially dense sides keep the original array. Once compacted,
            // retain the index even if a batch crosses the threshold again.
            internal void Finish()
            {
                if(Count<=Small) return;
                Pins=null;
                CompactIfSparse();
            }

            void CompactIfSparse()
            {
                if(Count>all.Length/2) return;
                Pins=new SimPin[Count];
                int i=0;
                foreach(var p in all)
                    if(p.isInput ? p.ConnectedTargetPins.Length!=0 : p.numInputConnections!=0)
                        Pins[i++]=p;
                IndexSlots();
            }

            void IndexSlots()
            {
                slots=new Dictionary<SimPin,int>(Count);
                for(int i=0;i<Count;i++) slots.Add(Pins[i],i);
            }

            internal void Change(SimPin pin,bool adding)
            {
                if(Pins==null)
                {
                    Count+=adding ? 1 : -1;
                    CompactIfSparse();
                }
                else if(adding)
                {
                    if(Count==Pins.Length) Array.Resize(ref Pins,Math.Min(all.Length,Math.Max(Small,Count*2)));
                    if(Count==Small && slots==null) IndexSlots();
                    slots?.Add(pin,Count);
                    Pins[Count++]=pin;
                }
                else
                {
                    int at=slots==null ? 0 : slots[pin];
                    if(slots==null) while(at<Count && Pins[at]!=pin) at++;
                    if(at==Count) throw new InvalidOperationException("Missing connected root port");
                    slots?.Remove(pin);
                    Count--;
                    if(at!=Count)
                    {
                        Pins[at]=Pins[Count];
                        if(slots!=null) slots[Pins[at]]=at;
                    }
                    Pins[Count]=null;
                }
            }
        }

        void ResetStableWires(bool ordered=false)
        {
#if SIM_TEST || UNITY_EDITOR
            long start=ProfileDrivers ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
#endif
            readyChildren?.ForgetEndpoints();
            driverChoices=null;
            DropSharedSchedule();
            sparseDriverEdits=independentDrivers=false;
            inputPorts=outputPorts=null;
            fixedPeers=null;
            fixedPeersValid=false;
            rotatingScopes=branchScopes=null;
            nestedTargets=null;
            canCheckWires=ordered;
            wireOrder=WireOrder.Unknown;
            pendingEdit=StableEdit.None;
#if SIM_TEST || UNITY_EDITOR
            if(ProfileDrivers) DriverReset+=System.Diagnostics.Stopwatch.GetTimestamp()-start;
#endif
        }

        // An order request with no stable edit is a mandatory traversal.
        // In particular, never downgrade a conflict or root expansion that
        // occurred earlier in the same (possibly paused) transaction.
        string PortOrderFallback(bool orderRequested)
        {
            if(snapshot) return "snapshot";
            if(!StablePorts || !StableWires) return "disabled";
            if(orderRequested && pendingEdit==StableEdit.None) return "pending traversal";
            if(!noCallbacks || recurrent.Length!=0) return "callbacks or recurrent drivers";
            if(wireOrder==WireOrder.Unknown && (!canCheckWires ||
               !(codeCount==root.SubChips.Length+2 ? VerifyWireOrder() : VerifyNestedOrder())))
                return "unproven order";
            return null;
        }

        void KeepPortOrder(bool input)
        {
            if(input) inputPorts?.Resize(root.InputPins);
            else outputPorts?.Resize(root.OutputPins);
            if(pendingEdit==StableEdit.None) pendingEdit=StableEdit.Interface;
        }

        // A single-driver edit at a root port never changes the set
        // of outstanding dependencies between children.
        bool BoundaryEdge(SimPin from,SimPin to) =>
            to.numInputConnections<=1 &&
            from.isInput==(from.parentChip==root) && to.isInput==(to.parentChip!=root) &&
            (from.parentChip==root || to.parentChip==root);

        // CLOCK reads the global tick. PULSE samples only its own input and
        // deadline. Neither observes the order among other ready operations.
        static bool IndependentCandidate(Op op) =>
            !op.Boundary && op.Chip.IsBuiltin && op.Chip.numInputsReady==0 &&
            op.Native==null && op.Region==null && !op.RequiresTick &&
            (op.Chip.Template?.Pure==true ||
             StableTimers && (op.Chip.ChipType is ChipType.Clock or ChipType.Pulse));

        bool VerifyWireOrder(bool collect=false)
        {
            canCheckWires=false;
            if(!noCallbacks || order!=null || single!=null ||
               recurrent.Length!=0 && !RootBusesOnly ||
               codeCount!=root.SubChips.Length+2 || root.Exit!=codeCount-1) return false;
            bool chain=true;
            SimPin[] receivers=null;
            peerEdges=0;
            // Degree is scratch space for Snapshot sorting. In SimpleDLS
            // each flat operation keeps its number of incoming peer wires.
            for(int i=1;i<codeCount-1;i++) code[i].Degree=0;
            for(int i=1;i<codeCount-1;i++)
            {
                var op=code[i];
                if(!IndependentCandidate(op)) return false;
                // For a fixed order every edge must point forward and each
                // immediate successor must wait for this child. Inductively
                // only one child is ready at a time, with no random choices.
                bool blocksNext=i==codeCount-2;
                foreach(var pin in op.Write)
                foreach(var target in pin.ConnectedTargetPins)
                {
                    if(target.parentChip==root)
                    {
                        if(!BoundaryEdge(pin,target)) return false;
                        continue;
                    }
                    if(!target.isInput || target.numInputConnections!=1 || target.Consumer<=i) return false;
                    code[target.Consumer].Degree++;
                    // A chain needs at least n-1 edges. Collect its common
                    // case in the validation pass, with room for one more.
                    // Denser graphs use the exact count after validation.
                    if(collect && chain)
                    {
                        receivers??=new SimPin[root.SubChips.Length];
                        if(peerEdges<receivers.Length) receivers[peerEdges]=target;
                    }
                    peerEdges++;
                    blocksNext|=target.Consumer==i+1;
                }
                chain &= blocksNext && root.SubChips[root.SubChips.Length-i]==op.Chip;
                if(!BranchWires && peerEdges!=0 && !chain) return false;
            }
            var inputs=IndexPorts && root.InputPins.Length>=64 ? new ConnectedPorts(root.InputPins) : null;
            foreach(var source in root.InputPins)
            {
                if(source.ConnectedTargetPins.Length==0) continue;
                inputs?.Collect(source);
                foreach(var target in source.ConnectedTargetPins)
                    if(!BoundaryEdge(source,target) &&
                       !(RootBusesOnly && target.isInput && target.parentChip!=root)) return false;
            }
            if(IndexPorts && root.OutputPins.Length>=64)
            {
                var outputs=new ConnectedPorts(root.OutputPins);
                foreach(var pin in root.OutputPins)
                {
                    if(pin.ConnectedTargetPins.Length!=0) return false;
                    if(pin.numInputConnections!=0) outputs.Collect(pin);
                }
                outputs.Finish();
                outputPorts=outputs;
            }
            inputs?.Finish();
            inputPorts=inputs;
#if SIM_TEST || UNITY_EDITOR
            if(inputPorts!=null || outputPorts!=null) PortBuilds++;
#endif
            wireOrder=peerEdges==0 ? WireOrder.Rotate : chain ? WireOrder.Fixed : WireOrder.Branches;
            if(wireOrder==WireOrder.Fixed && receivers!=null && peerEdges<=receivers.Length)
            {
                if(receivers.Length!=peerEdges) Array.Resize(ref receivers,peerEdges);
                fixedPeers=receivers;
                fixedPeersValid=true;
#if SIM_TEST || UNITY_EDITOR
                FixedBuilds++;
#endif
            }
            return true;
        }

        // Each custom boundary is a separate ready queue. For a forward,
        // single-driver graph the stable physical order is valid in every
        // scope. Peer inputs constrain the public order only in their parent.
        bool VerifyNestedOrder()
        {
            DropSharedSchedule();
            canCheckWires=false;
            if(order!=null || single!=null || recurrent.Length!=0 || !noCallbacks) return false;
#if SIM_TEST || UNITY_EDITOR
            NestedChecks++;
#endif
            var scopes=new List<SimChip>();
            var branches=new HashSet<SimChip>();
            var targets=new HashSet<SimPin>();
            peerEdges=0;
            for(int rank=0;rank<codeCount;rank++) code[rank].Degree=0;
            foreach(var op in ActiveCode)
            {
                if(!op.Boundary && !IndependentCandidate(op)) return false;
                if(op.Boundary && !op.ExitBoundary && op.Chip!=root)
                {
                    if(op.Chip.numInputsReady!=0) return false;
                    if(op.Chip.SubChips.Length>1) scopes.Add(op.Chip);
                }
                foreach(var source in op.Write)
                foreach(var target in source.ConnectedTargetPins)
                {
                    var scope=source.isInput ? op.Chip : op.Chip.Parent;
                    if(target.numInputConnections!=1 || target.Consumer<=op.Rank ||
                       scope!=(target.isInput ? target.parentChip.Parent : target.parentChip)) return false;
                    if(!source.isInput && target.isInput)
                    {
                        if(!BranchWires) return false;
                        code[target.Consumer].Degree++;
                        if(scope==root) peerEdges++;
                        else branches.Add(scope);
                    }
                    targets.Add(target);
                }
            }
            scopes.RemoveAll(branches.Contains);
            rotatingScopes=scopes;
            branchScopes=new List<SimChip>(branches);
            nestedTargets=targets;
            wireOrder=peerEdges==0 ? WireOrder.Rotate : WireOrder.Branches;
            return true;
        }

        void PermuteNested(SimChip[] children)
        {
            // Pending counts use global operation ranks. The ready mask
            // itself is reset to the sibling list on each call.
            if(wireOrder==WireOrder.Branches)
            {
                var index=GetReadyIndex(code.Length);
                if(index.UseSparseOrder(children)) index.PermuteSparse(children);
                else if(index.Permute(children,false)) wireOrder=WireOrder.Fixed;
#if SIM_TEST || UNITY_EDITOR
                NestedPermutations++;
#endif
            }
            // Internal permutations must leave the root's sparse slot history intact.
            if(branchScopes.Count!=0 && (nestedReady==null || nestedReady.Capacity<code.Length))
            {
                var replacement=new ReadyChildren(this,code.Length);
                nestedReady?.Dispose();
                nestedReady=replacement;
            }
            for(int i=branchScopes.Count-1;i>=0;i--)
            {
                if(nestedReady.Permute(branchScopes[i].SubChips,false))
                {
                    // A unique topological order is already in place. Root
                    // edits cannot change these internal peer dependencies.
                    int last=branchScopes.Count-1;
                    branchScopes[i]=branchScopes[last];
                    branchScopes.RemoveAt(last);
                }
#if SIM_TEST || UNITY_EDITOR
                NestedPermutations++;
#endif
            }
            foreach(var scope in rotatingScopes)
            {
                var list=scope.SubChips;
                var first=list[0];
                Array.Copy(list,1,list,0,list.Length-1);
                list[^1]=first;
            }
            foreach(var target in nestedTargets) Stamp(target);
            reindexChildren=true;
        }

        // In a verified flat plan the only operation that can change rank
        // besides the exit is the last child filling a hole. Moving it earlier
        // is safe only if it has no predecessor among the other children.
        bool CanKeepSectionOrder(EventPlan section,int at)
        {
            if(!StableSections || !StableWires || compiledBuses ||
               section!=null && (section.codeCount!=1 || !IndependentCandidate(section.code[0]))) return false;
            if(wireOrder==WireOrder.Unknown)
            {
                if(!canCheckWires) return false;
                if(codeCount==root.SubChips.Length+2 ? !VerifyWireOrder() : !VerifyNestedOrder()) return false;
            }
            if(rotatingScopes!=null)
                return section!=null || at==root.Exit-1 && !code[at].Boundary && code[at].Chip.Parent==root;
            if(peerEdges!=0 && !BranchWires) return false;
            return section!=null || at==root.Exit-1 || code[root.Exit-1].Degree==0;
        }

        void KeepSectionOrder(int at,bool adding)
        {
            // Invalidate positions encoded modulo the previous child count.
            // A formerly unique chain can now have another ready child.
            readyChildren?.ForgetEndpoints();
            wireOrder=peerEdges==0 ? WireOrder.Rotate : WireOrder.Branches;
            pendingEdit=StableEdit.Dependencies;
            if(adding) current.Mark(at);
            else
            {
                // A vector run cannot span a replacement of a different
                // type or reach the exit in the shortened last leaf.
                LimitGroups(at,at);
                if(at!=root.Exit)
                {
                    code[at].GroupEnd=0;
                    LimitGroups(root.Exit,root.Exit);
                }
            }
        }

        void TrackStableWire(SimPin source,SimPin target,Op producer,Op consumer,bool adding)
        {
            // Reject the whole batch on the first incompatible change.
            bool peer=source.parentChip!=root && target.parentChip!=root;
            bool supported=peer ? BranchWires && !source.isInput && target.isInput && producer.Rank<consumer.Rank :
                BoundaryEdge(source,target);
            if(!StableWires || !supported || target.numInputConnections!=(adding?1:0) ||
               peer && compiledBuses && !RootBusesOnly)
            {
                ResetStableWires();
                return;
            }
            if(wireOrder==WireOrder.Unknown)
            {
                // The wire has already changed. The first scan includes it.
                if(!canCheckWires) return;
                if(codeCount==root.SubChips.Length+2 ? !VerifyWireOrder(CollectFixedPeers && StampWires)
                                                     : !VerifyNestedOrder()) return;
            }
            else if(peer)
            {
                fixedPeersValid=false;
                int delta=adding ? 1 : -1;
                peerEdges+=delta;
                consumer.Degree+=delta;
                wireOrder=peerEdges==0 ? WireOrder.Rotate : WireOrder.Branches;
            }
            else
            {
                // Only the first or last wire changes source membership.
                // A direct root-to-root wire updates both sides.
                if(source.parentChip==root && source.ConnectedTargetPins.Length==(adding ? 1 : 0))
                    inputPorts?.Change(source,adding);
                if(target.parentChip==root) outputPorts?.Change(target,adding);
            }
            if(rotatingScopes!=null)
            {
                if(adding) nestedTargets.Add(target);
                else nestedTargets.Remove(target);
                // A port gaining fanout may exceed the original forwarding
                // scratch allocation. Use the ordinary exit operation for it.
                if(producer.ExitBoundary) source.Through=false;
            }
            if(peer && adding)
            {
                LimitGroups(producer.Rank,consumer.Rank);
                readyChildren?.TrackEndpoint(producer.Chip);
                readyChildren?.TrackEndpoint(consumer.Chip);
            }
            if(adding)
            {
                source.Sent=false; // An equal value can have a different author.
                current.Mark(producer.Rank);
            }
            current.Mark(consumer.Rank);
            pendingEdit=StableEdit.Dependencies;
        }

        // A lane group samples all its inputs before publishing any output.
        // Cap every run that could contain both ends of the new wire. Runs
        // never cross a Tree64 leaf. A removed edge can keep the shorter run.
        void LimitGroups(int writer,int reader)
        {
            if((writer>>6)!=(reader>>6)) return;
            for(int start=writer;start>=(writer & ~63);start--)
            {
                if(code[start].GroupEnd<=reader) continue;
                code[start].GroupEnd=reader;
#if SIM_TEST || UNITY_EDITOR
                LimitedGroups++;
#endif
            }
        }

        internal bool TryStableWireTick()
        {
            if(sharedPending && TrySharedStep()) return true;
            if(pendingEdit==StableEdit.None || !StableWires) return false;
            // A port alone cannot make an ineligible program eligible.
            // Keep the previous batch choice, including any deferred bind.
            if(pendingEdit==StableEdit.Dependencies) mixedPending=Mixed==null && !sparseDriverEdits;
            pendingEdit=StableEdit.None;
#if SIM_TEST || UNITY_EDITOR
            if(ProfileDrivers) DriverTickStart=System.Diagnostics.Stopwatch.GetTimestamp();
#endif
            Tick();
#if SIM_TEST || UNITY_EDITOR
            if(ProfileDrivers) DriverTickEnd=System.Diagnostics.Stopwatch.GetTimestamp();
#endif
            // Choosing slot zero and swapping it with each successive
            // tail is a left rotation. Keep execution ranks stable until
            // a dependent edit actually needs the public order again.
            var children=root.SubChips;
            bool sparse=false,stampedOutputs=false;
            if(wireOrder==WireOrder.Rotate && children.Length>1)
            {
                readyChildren?.RecordRotation(children.Length-1);
                var first=children[0];
                Array.Copy(children,1,children,0,children.Length-1);
                children[^1]=first;
#if SIM_TEST || UNITY_EDITOR
                OrderCopies+=children.Length;
#endif
                reindexChildren=true;
            }
            if(rotatingScopes!=null)
            {
                PermuteNested(children);
                return true;
            }
            if(wireOrder==WireOrder.Branches)
            {
                // The physical schedule is topological. Only the publicly
                // visible choice among ready siblings depends on slot order.
#if SIM_TEST || UNITY_EDITOR
                long start=MeasureOrder ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
#endif
                var index=GetReadyIndex(children.Length);
                sparse=index.UseSparseOrder(children);
#if SIM_TEST || UNITY_EDITOR
                long indexed=MeasureOrder ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
#endif
                if(sparse) index.PermuteSparse(children);
                else
                {
                    // A unique permutation changes the mode for the next
                    // edit. The current pass still visited every writer.
                    stampedOutputs=StampWires;
                    if(index.Permute(children,stampedOutputs)) wireOrder=WireOrder.Fixed;
                }
#if SIM_TEST || UNITY_EDITOR
                if(MeasureOrder)
                {
                    IndexTicks=indexed-start;
                    PermuteTicks=System.Diagnostics.Stopwatch.GetTimestamp()-indexed;
                }
#endif
                reindexChildren=true;
#if SIM_TEST || UNITY_EDITOR
                BranchPasses++;
#endif
            }
#if SIM_TEST || UNITY_EDITOR
            if(ProfileDrivers) DriverRotationEnd=System.Diagnostics.Stopwatch.GetTimestamp();
#endif
            if(!StampWires && wireOrder!=WireOrder.Rotate && !sparse)
            {
                foreach(var child in children)
                {
#if SIM_TEST || UNITY_EDITOR
                    ChildInputChecks+=child.InputPins.Length;
#endif
                    foreach(var target in child.InputPins)
                        if(target.numInputConnections!=0) Stamp(target);
                }
            }
            else
            {
                if(wireOrder==WireOrder.Fixed && !stampedOutputs) StampFixedPeers(children);
                var inputs=inputPorts?.Pins??root.InputPins;
                int count=inputPorts?.Pins!=null ? inputPorts.Count : inputs.Length;
#if SIM_TEST || UNITY_EDITOR
                PortMetadata+=count;
#endif
                for(int i=0;i<count;i++)
                foreach(var target in inputs[i].ConnectedTargetPins)
                    if(stampedOutputs || target.isInput) Stamp(target);
            }
            // A dense pass covers child-to-root wires. In that case the
            // input loop above also handles direct root-to-root wires.
            if(!stampedOutputs)
            {
                var outputs=outputPorts?.Pins??root.OutputPins;
                int length=outputPorts?.Pins!=null ? outputPorts.Count : outputs.Length;
#if SIM_TEST || UNITY_EDITOR
                PortMetadata+=length;
#endif
                for(int i=0;i<length;i++)
                    if(outputs[i].numInputConnections!=0) Stamp(outputs[i]);
            }
#if SIM_TEST || UNITY_EDITOR
            if(ProfileDrivers) DriverMetadataEnd=System.Diagnostics.Stopwatch.GetTimestamp();
#endif
            return true;
        }

        // Boundary edits cannot change the set of internal receivers.
        // Allocate only when a fixed chain actually skips the permutation.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        void StampFixedPeers(SimChip[] children)
        {
            if(!fixedPeersValid)
            {
                if(fixedPeers==null || fixedPeers.Length!=peerEdges) fixedPeers=new SimPin[peerEdges];
                int count=0;
                foreach(var child in children)
                foreach(var pin in child.OutputPins)
                foreach(var target in pin.ConnectedTargetPins)
                    if(target.isInput) fixedPeers[count++]=target;
                if(count!=peerEdges) throw new InvalidOperationException("Inconsistent fixed wire count");
                fixedPeersValid=true;
#if SIM_TEST || UNITY_EDITOR
                FixedBuilds++;
#endif
            }
            foreach(var target in fixedPeers) Stamp(target);
#if SIM_TEST || UNITY_EDITOR
            FixedStamps+=fixedPeers.Length;
#endif
        }

        static void Stamp(SimPin target)
        {
            target.lastUpdatedFrameIndex=Simulator.simulationFrame;
            target.numInputsReceivedThisFrame=target.numInputConnections;
        }
    }
}
