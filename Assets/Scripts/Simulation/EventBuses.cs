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
        internal long SkippedLinks, QuietTicks, SkippedChoices;
        sealed class Bus
        {
            internal readonly SimPin Target;
            internal readonly List<(SimPin source,int choice)> Drivers=new();
            internal Op Last;
            internal bool Dirty=true, Random, Transient, CanSkipReplay;
            internal Bus(SimPin target) => Target=target;
        }
        Bus[] buses=Array.Empty<Bus>();
        bool[] decisions;
        PcgAdvance[] prefix;
        bool compiledBuses;
        uint decisionSeed;
        int randomBuses;
        bool noCallbacks;
        internal int BusCount => buses.Length;
        internal int RandomBuses => randomBuses;
        Op[] required;

        // Compile only intervals entirely on one side of the observing rank.
        // A read interleaved with writes needs the ordered delivery interpreter.
        void BindBuses()
        {
            // Unlink the old owners before rebuilding. An edit can turn the
            // former last driver into an ordinary gate absent from recurrent.
            // Its old decision offsets are invalid in the new bus table.
            foreach(var previous in buses) previous.Last.Closing=null;
            compiledBuses=false;
            randomBuses=0;
            buses=Array.Empty<Bus>();
            required=recurrent;
            noCallbacks=!code.Any(o=>o.Chip?.Template?.Extension!=null);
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
                var reader=code[b.Target.Consumer];
                b.CanSkipReplay=ElideBusCopies && !reader.Boundary && !reader.RequiresTick &&
                    reader.Chip.IsBuiltin && ChipTypeHelper.IsBusOriginType(reader.Chip.ChipType) &&
                    reader.Read.Length==1 && reader.Read[0]==b.Target;
                (b.Last.Closing??=new List<Bus>()).Add(b);
            }
            required=recurrent.Where(o=>o.RequiresTick).ToArray();
            compiledBuses=true;
        }

        void QueueBus(Bus b,int producer)
        {
            if(producer>=0) b.Dirty=true;
            var last=b.Last;
            if(producer==last.Rank || IsReady(last.Rank)) return;
            last.DeliveryOnly=true;
            WakeCurrent(last.Rank);
        }

        void PrepareBuses()
        {
            decisionSeed=Simulator.Pcg;
            if(Advance)
                Simulator.Pcg=prefix[decisions.Length].Apply(decisionSeed);
            else
                for(int i=0;i<decisions.Length;i++) decisions[i]=Simulator.RandomBool();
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
                dest.lastUpdatedFrameIndex=Simulator.simulationFrame;
                dest.numInputsReceivedThisFrame=b.Drivers.Count;
                Deliveries+=b.Drivers.Count;
                Links+=b.Drivers.Count;
            }
        }
    }
}
