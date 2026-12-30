using System;
using System.Collections.Generic;

namespace DLS.Simulation
{
    internal sealed partial class EventPlan
    {
        internal static readonly bool LocalDrivers=
            Array.IndexOf(Environment.GetCommandLineArgs(),"-orderedDriverEdits")<0;
        bool sparseDriverEdits,independentDrivers;
        List<(Bus bus,int driver)> driverChoices;

        bool RootBusesOnly => LocalDrivers && compiledBuses && indexed && recurrent.Length==1 && recurrent[0]==code[0];

        // After an independent edit all sources are sampled at rank zero.
        // Fold their marks into the first sparse leaf instead of walking
        // Tree64 up and down for the entry and its immediate readers.
        // Keep timers, indexed inputs, dense leaves and conflicts on Tick.
#if SIM_TEST || UNITY_EDITOR
        internal long InputLeaves;
#endif
        bool TryInputLeaf()
        {
            if(!LocalDrivers || !LocalLeaves || snapshot || !bound || rotatingScopes!=null ||
               recurrent.Length!=0 || compiledBuses || inputPorts!=null || order!=null ||
               clocks.Length!=0 || keys.Length!=0 || calendar.Count!=0 || !next.Empty ||
               !noCallbacks || current.Full(0)) return false;

            var pins=root.InputPins;
            ulong mask=current.TakeChunk(0);
            for(int i=0;i<external.Length;i++)
            {
                uint value=pins[i].State;
                if(external[i]==value) continue;
                external[i]=value;
                mask|=1;
            }
#if SIM_TEST || UNITY_EDITOR
            PortSamples+=pins.Length;
            InputLeaves++;
#endif
            exitScheduled=false;
            if(mask!=0)
            {
                Partial++;
                activeChunk=0;
                ready=mask;
                try
                {
                    if((ready&1)!=0)
                    {
                        ready&=~1UL;
                        Executed++;
                        Forward(code[0],false);
                    }
                    // Let Drain handle non-bit instructions and vector runs.
                    while(ready!=0)
                    {
                        int rank=DLS.Kernel.Tree64.FirstBit(ready);
                        var op=code[rank];
                        if(op.BitTable<0 || op.DeliveryOnly || op.DrawBefore || op.FeedbackEnd!=0 ||
                           op.GroupEnd-rank>=8 && ((ready>>rank)&255)==255) break;
                        ready&=ready-1;
                        Executed++;
                        StoreBit(op,(uint)(op.BitTable>>(int)BitIndex(op))&1u);
                        Forward(op,false);
                    }
                }
                finally
                {
                    while(ready!=0)
                    {
                        current.Mark(DLS.Kernel.Tree64.FirstBit(ready));
                        ready&=ready-1;
                    }
                    activeChunk=-1;
                }
            }
            if(!current.Empty) Drain(false);
            else if(mask==0) QuietTicks++;
            (current,next)=(next,current);
            return true;
        }

        // Check the old schedule before mutating either adjacency list. Root
        // deliveries precede every child. A forward DAG always has a ready
        // child, so neither random tie breaking nor the bus exception runs.
        // For peer conflicts require a unique topological order as well:
        // two independent writers may exchange places on a public rotation.
        string DriverOrderFallback(SimPin source,SimPin target,Op producer,Op consumer,bool adding)
        {
            if(!LocalDrivers || !StableWires || !SparseBuses || !EventBuses || !Simulator.FastConflicts)
                return "driver index disabled";
            if(!noCallbacks || order!=null || rebuildOrder || required.Length!=0)
                return "observable or dynamic driver order";
            if(consumer.Boundary || !target.isInput || source.isInput!=(source.parentChip==root) ||
               codeCount!=root.SubChips.Length+2 || rotatingScopes!=null)
                return "non-flat driver boundary";
            if(producer.Rank>=consumer.Rank) return "backward driver or cycle";
            if(wireOrder==WireOrder.Unknown && canCheckWires && independentDrivers &&
               (recurrent.Length==0 || RootBusesOnly))
            {
                canCheckWires=false;
                peerEdges=0;
                wireOrder=WireOrder.Rotate;
            }
            if(wireOrder==WireOrder.Unknown && (!canCheckWires || !VerifyWireOrder()))
                return "unverified driver order";
            if(producer.Boundary && (target.Sources is SimPin first ? first.parentChip==root :
               buses[target.BusIndex].Last==code[0])) return null;
            if(!BranchWires || wireOrder!=WireOrder.Fixed) return "peer choice order can change";
            // In a unique topological order each adjacent pair has a
            // direct dependency. Losing a longer edge cannot break it.
            if(!adding && !producer.Boundary && producer.Rank+1==consumer.Rank)
                return "peer removal can split fixed chain";
            return null;
        }

        int CompareDrivers(SimPin a,SimPin b)
        {
            if(a==b) return 0;
            if(a.parentChip==b.parentChip) return PinOrder(a,b);
            return SourceOperation(a).Rank.CompareTo(SourceOperation(b).Rank);
        }

        // Offsets belong to deliveries in writer/pin/fan-out order, not to
        // the order in which edges were added or buses became active.
        void IndexDriverChoices()
        {
            driverChoices=new List<(Bus,int)>(busDraws);
            for(int i=0;i<busDraws;i++) driverChoices.Add(default);
            for(int i=0;i<BusCount;i++)
            {
                var bus=buses[i];
                for(int j=1;j<bus.Drivers.Count;j++) driverChoices[bus.Drivers[j].choice]=(bus,j);
            }
        }

        int InsertChoices(Bus bus,SimPin pin,int first)
        {
            int lo=0,hi=driverChoices.Count;
            while(lo<hi)
            {
                int mid=(lo+hi)>>1;
                var (other,index)=driverChoices[mid];
                if(CompareDrivers(other.Drivers[index].source,pin)<0) lo=mid+1;
                else hi=mid;
            }
            // Only the first occurrence of a target's first writer is free.
            // Equal parallel edges remain distinct, even if interleaved.
            int changed=driverChoices.Count;
            HashSet<SimPin> seen=null;
            foreach(var dest in pin.ConnectedTargetPins)
            {
                if(dest.numInputConnections<=1) continue;
                var other=buses[dest.BusIndex];
                if(other.Drivers[0].source==pin && (seen??=new HashSet<SimPin>()).Add(dest)) continue;
                if(other==bus)
                {
                    changed=Math.Min(changed,lo);
                    driverChoices.Insert(lo,(bus,first++));
                }
                lo++;
            }
            return changed;
        }

        void ReplaceChoices(Bus old,Bus replacement)
        {
            int changed=old?.Drivers[1].choice??driverChoices.Count;
            if(old!=null)
                for(int j=old.Drivers.Count-1;j>0;j--) driverChoices.RemoveAt(old.Drivers[j].choice);
            if(replacement!=null)
            {
                var drivers=replacement.Drivers;
                for(int j=1;j<drivers.Count;j++)
                    if(j==1 || drivers[j].source!=drivers[j-1].source)
                        changed=Math.Min(changed,InsertChoices(replacement,drivers[j].source,j));
            }
            busDraws=driverChoices.Count;
            if(busDraws==0) return;
            // Only the suffix following the first changed decision can move.
            for(int i=changed;i<busDraws;i++)
            {
                var (bus,j)=driverChoices[i];
                var entry=bus.Drivers[j];
                if(entry.choice==i) continue;
                bus.Drivers[j]=(entry.source,i);
            }
            if(prefix==null || prefix.Length<=busDraws)
            {
                int start=prefix?.Length??0;
                Array.Resize(ref prefix,Math.Max(busDraws+1,start*2));
                for(int i=start;i<prefix.Length;i++) prefix[i]=new PcgAdvance(i);
            }
            if(decisions==null || decisions.Length<busDraws)
                Array.Resize(ref decisions,prefix.Length-1);
        }

        void RemoveBus(Bus bus)
        {
            if(bus.Random) randomBuses--;
            bus.Random=bus.Dirty=bus.Transient=false;
            TrackBus(bus);
            driverCount-=bus.Drivers.Count;
            var closing=bus.Last.Closing;
            var last=closing[^1];
            closing[last.ClosingSlot=bus.ClosingSlot]=last;
            closing.RemoveAt(closing.Count-1);
            if(closing.Count==0) bus.Last.Closing=null;
            int slot=bus.Target.BusIndex;
            var moved=buses[--BusCount];
            buses[moved.Target.BusIndex=slot]=moved;
            stamps[slot]=moved.Target;
            buses[BusCount]=null;
            stamps[BusCount]=null;
            activeBuses[activeCount]=null;
            bus.Target.BusIndex=-1;
        }

        Bus AddBus(SimPin target)
        {
            if(BusCount==buses.Length)
            {
                int size=Math.Max(2,BusCount*2);
                Array.Resize(ref buses,size);
                Array.Resize(ref stamps,size);
                Array.Resize(ref activeBuses,size);
            }
            var bus=new Bus(target);
            target.BusIndex=BusCount;
            buses[BusCount]=bus;
            stamps[BusCount++]=target;
            var pins=new List<SimPin>(target.numInputConnections);
            target.CollectSources(pins);
            pins.Sort(CompareDrivers);
            foreach(var pin in pins) bus.Drivers.Add((pin,-1));
            bus.Last=SourceOperation(pins[^1]);
            AttachClosing(bus);
            driverCount+=pins.Count;
            TrackBus(bus);
            return bus;
        }

        void UpdateDriverBus(SimPin source,SimPin target,Op producer,Op consumer,bool adding,int before)
        {
            RememberWork(producer);
            RememberWork(consumer);
            if(driverChoices==null) IndexDriverChoices();
            var old=before>1 ? buses[target.BusIndex] : null;
            if(old!=null) RemoveBus(old);
            var replacement=target.numInputConnections>1 ? AddBus(target) : null;
            ReplaceChoices(old,replacement);
            indexed=compiledBuses=BusCount!=0;
            var affected=new HashSet<SimPin> { source };
            target.CollectSources(affected);
            RefreshConflictDrivers(affected);
            if(producer.Boundary)
            {
                if(source.ConnectedTargetPins.Length==(adding ? 1 : 0)) inputPorts?.Change(source,adding);
            }
            else
            {
                int delta=adding ? 1 : -1;
                peerEdges+=delta;
                consumer.Degree+=delta;
                fixedPeersValid=false;
                if(adding) LimitGroups(producer.Rank,consumer.Rank);
            }
            if(target.Sources is SimPin survivor)
            {
                // Resend even an equal level: the removed driver may have
                // supplied the visible author. It can differ from producer.
                var writer=SourceOperation(survivor);
                RememberWork(writer);
                EditTransaction.Current?.Save(survivor);
                survivor.Sent=false;
                current.Mark(writer.Rank);
            }
            current.Mark(consumer.Rank);
            pendingEdit=StableEdit.Dependencies;
            // A packed plan stores a different delivery order and its return
            // path marks every gate. Keep this verified flat graph sparse.
            InvalidateMixed();
            sparseDriverEdits=true;
        }
    }
}
