using System;
using System.Collections.Generic;
using System.Linq;
using DLS.Description;

namespace DLS.Simulation
{
    // Precompute the affine prefix for each random decision. Never jump over
    // a tick or a read of the RNG by managed code.
    internal readonly struct PcgAdvance
    {
        readonly uint mul, add;
        internal PcgAdvance(int steps)
        {
            if(steps<0) throw new ArgumentOutOfRangeException(nameof(steps));
            unchecked
            {
                uint m=747796405, c=2891336453;
                mul=1; add=0;
                while(steps!=0)
                {
                    if((steps&1)!=0) { mul*=m; add=add*m+c; }
                    c*=m+1; m*=m;
                    steps>>=1;
                }
            }
        }
        internal uint Apply(uint s) => unchecked(s*mul+add);
    }

    internal sealed partial class EventPlan
    {
        internal static bool EventBuses=true, Advance=Array.IndexOf(Environment.GetCommandLineArgs(),"-serialPcg")<0, Quiet=true;
        internal static bool ElideBusCopies=Array.IndexOf(Environment.GetCommandLineArgs(),"-retainBusCopies")<0;
        internal static bool HeldBuses=Array.IndexOf(Environment.GetCommandLineArgs(),"-noHeldBuses")<0;
#if SIM_TEST || UNITY_EDITOR
        internal long HeldBusTicks;
#endif
        internal long SkippedLinks, QuietTicks, SkippedChoices;
        sealed class Bus
        {
            internal readonly SimPin Target;
            internal readonly List<(SimPin source,int choice)> Drivers=new();
            internal Op Last;
            internal bool Dirty=true, Random, Transient, CanSkipReplay;
            internal int Active=-1, ClosingSlot;
            internal Bus(SimPin target) => Target=target;
        }
        Bus[] buses=Array.Empty<Bus>();
        // Only the flat stamp array is mandatory on a stable tick (public SimPin ABI).
        internal static bool SparseBuses=Array.IndexOf(Environment.GetCommandLineArgs(),"-scanBuses")<0;
        internal long BusVisits;
        Bus[] activeBuses;
        SimPin[] stamps;
        int activeCount, activeLinks, driverCount;
        bool indexed;
        Op[] activeResolvers;
        int resolverCount;
        PcgAdvance snapshotAdvance;
        bool[] decisions;
        PcgAdvance[] prefix;
        bool compiledBuses;
        uint decisionSeed;
        int randomBuses;
        bool noCallbacks;
        internal int BusCount { get; private set; }
        int busDraws;
        internal int RandomBuses => randomBuses;
        Op[] required;

        // Compile only intervals entirely on one side of the observing rank.
        // A read interleaved with writes needs the ordered delivery interpreter.
        void BindBuses()
        {
            // Unlink the old owners before rebuilding. An edit can turn the
            // former last driver into an ordinary gate absent from recurrent.
            // Its old decision offsets are invalid in the new bus table.
            for(int i=0;i<BusCount;i++) buses[i].Last.Closing=null;
            BusCount=busDraws=0;
            indexed=false;
            activeCount=activeLinks=driverCount=resolverCount=0;
            compiledBuses=false;
            randomBuses=0;
            buses=Array.Empty<Bus>();
            required=recurrent;
            noCallbacks=!ActiveCode.Any(o=>o.Chip?.Template?.Extension!=null);
            if(snapshot) BindSnapshotChoices();
            if(snapshot || !EventBuses || !Simulator.FastConflicts || !noCallbacks ||
               order!=null || recurrent.Length==0) return;
            var targets=new Dictionary<SimPin,Bus>();
            int draws=0;
            foreach(var op in recurrent.OrderBy(o=>o.Rank))
            foreach(var pin in op.Write)
            foreach(var dest in pin.ConnectedTargetPins)
            {
                if(dest.numInputConnections<=1) continue;
                if(!targets.TryGetValue(dest,out var bus)) targets.Add(dest,bus=new Bus(dest));
                else if((bus.Last.Rank<dest.Consumer)!=(op.Rank<dest.Consumer)) return;
                bus.Drivers.Add((pin,bus.Last==null ? -1 : draws++));
                bus.Last=op;
            }
            if(draws==0 || targets.Values.Any(b=>b.Drivers.Count!=b.Target.numInputConnections)) return;
            buses=targets.Values.ToArray();
            BusCount=buses.Length;
            busDraws=draws;
            decisions=new bool[draws];
            prefix=new PcgAdvance[draws+1];
            for(int i=0;i<=draws;i++) prefix[i]=new PcgAdvance(i);
            for(int i=0;i<buses.Length;i++)
            {
                var b=buses[i];
                b.Target.BusIndex=i;
                // All writes precede (or all follow) the read, and this plan
                // has neither callbacks nor dynamic ordering. The built-in
                // bus origin only copies its one input. Replaying a stable
                // prefix that returns to the same value cannot affect it.
                // Do not remove the initial resolution or any dirty wake.
                AttachClosing(b);
            }
            indexed=SparseBuses;
            if(indexed)
            {
                activeBuses=(Bus[])buses.Clone();
                stamps=new SimPin[buses.Length];
                activeCount=buses.Length;
                for(int i=0;i<activeCount;i++)
                {
                    var b=buses[i];
                    stamps[i]=b.Target;
                    b.Active=i;
                    driverCount+=b.Drivers.Count;
                }
                activeLinks=driverCount;
            }
            required=recurrent.Where(o=>o.RequiresTick).ToArray();
            compiledBuses=true;
        }

        void AttachClosing(Bus b)
        {
            var reader=code[b.Target.Consumer];
            b.CanSkipReplay=ElideBusCopies && !reader.Boundary && !reader.RequiresTick &&
                reader.Chip.IsBuiltin && ChipTypeHelper.IsBusOriginType(reader.Chip.ChipType) &&
                reader.Read.Length==1 && reader.Read[0]==b.Target;
            var closing=b.Last.Closing??=new List<Bus>();
            b.ClosingSlot=closing.Count;
            closing.Add(b);
        }

        // Membership changes only during Drain, never while enumerating the
        // dense active prefix. A dirty wake already schedules the last writer.
        void TrackBus(Bus b)
        {
            if(b.Random || b.Dirty || (b.Transient && !b.CanSkipReplay))
            {
                if(b.Active>=0) return;
                activeBuses[b.Active=activeCount++]=b;
                activeLinks+=b.Drivers.Count;
            }
            else if(b.Active>=0)
            {
                var moved=activeBuses[--activeCount];
                activeBuses[b.Active]=moved;
                moved.Active=b.Active;
                b.Active=-1;
                activeLinks-=b.Drivers.Count;
            }
        }

        // Wire edits only invalidate decision offsets. Do not rescan the
        // gate plan or change the order of the other random decisions.
        void BindSnapshotChoices()
        {
            indexed=false;
            resolverCount=0;
            activeResolvers=null;
            if(splitResolvers)
            {
                BindResolverSlots();
                return;
            }
            if(SparseBuses && EventBuses && Simulator.FastConflicts &&
                noCallbacks && Advance && conflicts.Count!=0)
            {
                activeResolvers=conflicts.ToArray();
                resolverCount=activeResolvers.Length;
                int total=0;
                for(int i=0;i<resolverCount;i++)
                {
                    var op=activeResolvers[i];
                    op.ActiveResolver=i;
                    op.ChoicePrefix=new PcgAdvance(total);
                    total+=op.Choices.Length;
                }
                snapshotAdvance=new PcgAdvance(total);
                indexed=true;
            }
        }

        void TrackResolver(Op op)
        {
            if(splitResolvers)
            {
                SetResolverActive((ResolverOp)op,!op.Reusable);
                return;
            }
            if(!op.Reusable)
            {
                if(op.ActiveResolver<0) activeResolvers[op.ActiveResolver=resolverCount++]=op;
            }
            else if(op.ActiveResolver>=0)
            {
                var moved=activeResolvers[--resolverCount];
                activeResolvers[op.ActiveResolver]=moved;
                moved.ActiveResolver=op.ActiveResolver;
                op.ActiveResolver=-1;
            }
        }

        void QueueBus(Bus b,int producer)
        {
            if(producer>=0) b.Dirty=true;
            var last=b.Last;
            if(producer==last.Rank || IsReady(last.Rank)) return;
            last.DeliveryOnly=true;
            WakeCurrent(last.Rank);
        }

        // Only within a batch, after a normal step sampled all external inputs.
        // BindBuses excludes Snapshot, callbacks, interleaved reads and dynamic
        // order. An empty active set excludes dirty, random and replay wakes.
        internal bool CanHoldBuses => compiledBuses && indexed && activeCount==0 &&
            current.Empty && next.Empty && required.Length==0 && calendar.Count==0 &&
            keys.Length==0 && clocks.Length==0 && noCallbacks && order==null &&
            HeldBuses && Quiet && InputEvents && Advance;

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        void StampBuses(long frame)
        {
            var pins=stamps;
            if(BusCount==pins.Length)
            {
                foreach(var pin in pins) pin.lastUpdatedFrameIndex=frame;
            }
            else for(int i=0;i<BusCount;i++) pins[i].lastUpdatedFrameIndex=frame;
        }

        internal void HeldBusTick(uint seed,long frame)
        {
            decisionSeed=seed;
            Simulator.Pcg=prefix[busDraws].Apply(seed);
            StampBuses(frame);
            SkippedLinks+=driverCount;
            ReusedResolutions+=BusCount;
            QuietTicks++;
#if SIM_TEST || UNITY_EDITOR
            HeldBusTicks++;
#endif
        }

        void PrepareBuses()
        {
            decisionSeed=Simulator.Pcg;
            if(Advance)
                Simulator.Pcg=prefix[busDraws].Apply(decisionSeed);
            else
                for(int i=0;i<busDraws;i++) decisions[i]=Simulator.RandomBool();
            if(indexed)
            {
                StampBuses(Simulator.simulationFrame);
                BusVisits+=activeCount;
                SkippedLinks+=driverCount-activeLinks;
                ReusedResolutions+=BusCount-activeCount;
                for(int i=0;i<activeCount;i++)
                {
                    var bus=activeBuses[i];
                    if(bus.Random) bus.Dirty=true;
                    QueueBus(bus,-1);
                }
                return;
            }
            BusVisits+=buses.Length;
            foreach(var b in buses)
            {
                if(b.Random) b.Dirty=true;
                if(b.Dirty || (b.Transient && !b.CanSkipReplay)) QueueBus(b,-1);
                else
                {
                    b.Target.lastUpdatedFrameIndex=Simulator.simulationFrame;
                    SkippedLinks+=b.Drivers.Count;
                    ReusedResolutions++;
                }
            }
        }

        void CloseBuses(Op op)
        {
            if(op.Closing==null) return;
            foreach(var b in op.Closing)
            {
                var dest=b.Target;
                if(!b.Dirty)
                {
                    // Last may also run for an unrelated output or another
                    // bus. A stable copy was already accounted for in Prepare.
                    if(b.Transient && !b.CanSkipReplay)
                    {
                        Mark(dest.Consumer,op.Rank,false);
                        dest.lastUpdatedFrameIndex=Simulator.simulationFrame;
                        SkippedLinks+=b.Drivers.Count;
                        ReusedResolutions++;
                    }
                    continue;
                }
                uint initial=dest.State;
                bool conflict=false, touched=false;
                foreach(var (source,offset) in b.Drivers)
                {
                    if(offset<0) dest.Copy(source);
                    else
                    {
                        uint a=dest.State, v=source.State;
                        bool opposite=((a^v)&~((a|v)>>16)&65535u)!=0;
                        conflict|=opposite;
                        bool choice=false;
                        if(!Advance) choice=decisions[offset];
                        else if(opposite)
                        {
                            uint before=prefix[offset].Apply(decisionSeed);
                            choice=Simulator.RandomBool(ref before);
                        }
                        else SkippedChoices++;
                        dest.Resolve(source,choice);
                    }
                    touched|=initial!=dest.State;
                }
                if(touched) Mark(dest.Consumer,op.Rank,false);
                // On later ticks the start value is the final value. A change
                // in any prefix is observable as a wake-up even after a return.
                b.Transient=touched && initial==dest.State;
                b.Dirty=initial!=dest.State;
                if(b.Random!=conflict) randomBuses+=conflict ? 1 : -1;
                b.Random=conflict;
                if(indexed) TrackBus(b);
                dest.lastUpdatedFrameIndex=Simulator.simulationFrame;
                dest.numInputsReceivedThisFrame=b.Drivers.Count;
                Deliveries+=b.Drivers.Count;
                Links+=b.Drivers.Count;
            }
        }
    }
}
