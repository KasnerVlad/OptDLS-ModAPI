using System;
using System.Linq;

namespace DLS.Simulation
{
    // Only pure regions with equal path lengths per output can enter the timed path.
    // The queue stores every transition, including a return to the current value.
    internal sealed class Region
    {
        readonly SimChip chip;
        readonly TruthTable table;
        PureProgram fallback;
        PureProgram View => fallback ??= new PureProgram(chip);
        readonly uint[][] values, history;
        readonly long[] due, changes;
        uint[] visible, live;
        readonly uint[] immediate;
        long lastChange;
        readonly int delay;
        readonly bool[][] pending;
        readonly int[] offsets;
        int first, count, cursor=-1;
        long start=-1, restored=-1;
        SnapshotReference replay;
        internal readonly bool Snapshot;

        internal Region(SimChip c,bool snapshot)
        {
            chip=c;
            table=c.Template.Table;
            Snapshot=snapshot;
            delay=snapshot ? table.delayTicks : 1;
            if(snapshot || !chip.SlotView && table.zPolicy!="data") fallback=new PureProgram(c);
            // SimpleDLS has a single observation point. No timer, queue or
            // editor scratch arrays are needed to execute an immediate LUT.
            if(!snapshot)
            {
                immediate=new uint[c.InputPins.Length];
                return;
            }
            int window=delay==1 ? 1 : table.historyTicks+1;
            changes=new long[window];
            history=Enumerable.Range(0,window).Select(_=>new uint[c.InputPins.Length]).ToArray();
            live=new uint[c.InputPins.Length];
            visible=new uint[c.OutputPins.Length];
            due=new long[delay+1];
            if(snapshot && table.outputDelays!=null)
            {
                offsets=table.outputDelays;
                pending=Enumerable.Range(0,due.Length).Select(_=>new bool[visible.Length]).ToArray();
            }
            values=Enumerable.Range(0,due.Length).Select(_=>new uint[c.OutputPins.Length]).ToArray();
        }

        void Push(long tick,uint[] data)
        {
            int pos=(first+count++)%due.Length;
            due[pos]=tick;
            for(int i=0;i<visible.Length;i++) values[pos][i]=data==null ? chip.OutputPins[i].State : data[i];
        }

#if SIM_TEST || UNITY_EDITOR
        internal ulong SampleDigest(ulong h)
        {
            FlushBit();
            h=(h^(ulong)start)*1099511628211UL;
            h=(h^(ulong)cursor)*1099511628211UL;
            h=(h^(ulong)lastChange)*1099511628211UL;
            if(immediate!=null)
                foreach(uint x in immediate) h=(h^x)*1099511628211UL;
            if(chip.ClosedInputs!=null)
                foreach(uint x in chip.ClosedInputs) h=(h^x)*1099511628211UL;
            return h;
        }
#endif

        internal object Checkpoint()
        {
            FlushBit();
            // Keep the existing journal schema, including the two unused slots.
            if(!Snapshot) return new { delay,start,first,count,due=new long[2],
                values=new[]{new uint[chip.OutputPins.Length],new uint[chip.OutputPins.Length]},
                cursor,changes=new[]{lastChange},history=new[]{immediate},pending };
            return new { delay,start,first,count,due,values,cursor,changes,history,pending };
        }

        internal void Load(Newtonsoft.Json.Linq.JObject data)
        {
            FlushBit();
            if ((int)data["delay"]!=delay) throw new System.IO.InvalidDataException("Region timing changed");
            start=(long)data["start"];
            first=(int)data["first"];
            count=(int)data["count"];
            cursor=(int)data["cursor"];
            restored=-1;
            if(!Snapshot)
            {
                if(first!=0 || count!=0 || cursor!=(start<0 ? -1 : 0))
                    throw new System.IO.InvalidDataException("Unexpected immediate LUT state");
                lastChange=(long)data["changes"][0];
                var row=data["history"][0].ToObject<uint[]>();
                if(row.Length!=immediate.Length) throw new System.IO.InvalidDataException("LUT width changed");
                row.CopyTo(immediate,0);
                if(chip.SlotView && start>=0) chip.ClosedInputs=row;
                return;
            }
            if(pending!=null) data["pending"].ToObject<bool[][]>().CopyTo(pending,0);
            data["due"].ToObject<long[]>().CopyTo(due,0);
            data["changes"].ToObject<long[]>().CopyTo(changes,0);
            data["values"].ToObject<uint[][]>().CopyTo(values,0);
            data["history"].ToObject<uint[][]>().CopyTo(history,0);
        }

        internal void Invalidate()
        {
            FlushBit();
            start=restored=cursor=-1;
            first=count=0;
            if(pending!=null)
            {
                Array.Clear(due,0,due.Length);
                foreach(var row in pending) Array.Clear(row,0,row.Length);
            }
        }

        // Each output has one fixed transport delay, so two writes to the
        // same output never share a deadline. Different outputs may coincide.
        void Schedule(long now,int delta,int pin,uint value)
        {
            if(now>long.MaxValue-delta) return;
            long tick=now+delta;
            int slot=(int)(tick%due.Length);
            due[slot]=tick;
            values[slot][pin]=value;
            pending[slot][pin]=true;
        }

        long Publish(long now)
        {
            int slot=(int)(now%due.Length);
            if(due[slot]==now)
            {
                for(int i=0;i<visible.Length;i++)
                    if(pending[slot][i])
                    {
                        chip.OutputPins[i].State=values[slot][i];
                        pending[slot][i]=false;
                    }
                due[slot]=0;
            }
            long next=-1;
            foreach(long tick in due) if(tick>now && (next<0 || tick<next)) next=tick;
            return next;
        }

        // A zero-delay LUT needs only its first tick and last actual sample.
        // Keep these together while executing the program. Live inputs may
        // already hold next tick's values by the time a view is requested.
        internal sealed class BitSample
        {
            internal long First=-1,Last;
            internal uint A,B;
            internal bool Closed;
        }

        BitSample sample;
        internal BitSample BindBit() => sample ??= new BitSample {Closed=chip.Closed};

        internal void FlushBit(bool expanding=false)
        {
            if(sample==null) return;
            if(expanding) sample.Closed=false;
            if(sample.First<0) return;
            if(start<0) start=sample.First;
            cursor=0;
            lastChange=sample.Last;
            immediate[0]=sample.A;
            if(immediate.Length==2) immediate[1]=sample.B;
            if(chip.Closed)
            {
                var saved=chip.ClosedInputs ??= new uint[immediate.Length];
                saved[0]=sample.A;
                if(immediate.Length==2) saved[1]=sample.B;
            }
            sample.First=-1;
        }

        internal void CommitBit(uint result)
        {
            if(sample!=null) FlushBit();
            long now=Simulator.simulationFrame;
            if(start<0) start=now;
            cursor=0;
            lastChange=now;
            var pins=chip.InputPins;
            var row=immediate;
            row[0]=pins[0].State;
            if(pins.Length==2) row[1]=pins[1].State;
            if(chip.Closed)
            {
                var saved=chip.ClosedInputs ??= new uint[pins.Length];
                saved[0]=row[0];
                if(pins.Length==2) saved[1]=row[1];
                var source=chip.Template.Ports[chip.Template.OutputDrivers[0]];
                chip.OutputPins[0].latestSourceParentChipID=source[0];
                chip.OutputPins[0].latestSourceID=source[1];
            }
            chip.OutputPins[0].State=result;
        }

        internal long Evaluate()
        {
            if(sample!=null) FlushBit();
            long now=Simulator.simulationFrame;
            bool changed=start<0;
            if(!Snapshot)
            {
                var pins=chip.InputPins;
                for(int i=0;i<pins.Length;i++)
                {
                    uint value=pins[i].State;
                    changed|=immediate[i]!=value;
                    immediate[i]=value;
                }
                if(!changed) return -1;
                if(start<0) start=now;
                cursor=0;
                lastChange=now;
                if(chip.Closed) chip.EvaluateClosed();
                else if(!Simulator.UseTables || !table.Apply(chip,Simulator.Direct)) View.Run();
                return -1;
            }
            if(changed)
            {
                start=now;
                for(int i=0;i<delay-1 && now<=long.MaxValue-i;i++)
                {
                    if(pending==null) Push(now+i,table.startupEvents[i]);
                    else for(int pin=0;pin<visible.Length;pin++)
                        if(i<offsets[pin]-1) Schedule(now,i,pin,table.startupEvents[i][pin]);
                }
                for(int i=0;i<visible.Length;i++) visible[i]=chip.OutputPins[i].State;
                View.Run();
                for(int i=0;i<visible.Length;i++) chip.OutputPins[i].State=visible[i];
            }
            else for(int i=0;i<live.Length;i++) changed |= history[cursor][i]!=chip.InputPins[i].State;
            if(changed)
            {
                cursor=(cursor+1)%history.Length;
                changes[cursor]=now;
                for(int i=0;i<live.Length;i++) history[cursor][i]=chip.InputPins[i].State;
                // The output is already in its final slot. Snapshot delivery
                // still takes place in the caller's separate commit phase.
                if(delay==1 && pending==null)
                {
                    if(chip.Closed) chip.EvaluateClosed();
                    else if(!Simulator.UseTables || !table.Apply(chip,Simulator.Direct)) View.Run();
                    return -1;
                }
                for(int i=0;i<visible.Length;i++) visible[i]=chip.OutputPins[i].State;
                if(chip.Closed) chip.EvaluateClosed();
                else if(!Simulator.UseTables || !table.Apply(chip,Simulator.Direct)) View.Run();
                if(pending==null)
                {
                    if(now<=long.MaxValue-(delay-1)) Push(now+(delay-1),null);
                }
                else for(int i=0;i<visible.Length;i++) Schedule(now,offsets[i]-1,i,chip.OutputPins[i].State);
                for(int i=0;i<visible.Length;i++) chip.OutputPins[i].State=visible[i];
            }
            if(pending!=null) return Publish(now);
            if(count>0 && due[first]<=now)
            {
                for(int i=0;i<visible.Length;i++) chip.OutputPins[i].State=values[first][i];
                first=(first+1)%due.Length;
                count--;
            }
            return count>0 ? due[first] : -1;
        }

        static void Clear(SimChip c)
        {
            foreach(var p in c.InputPins) p.Reset(false);
            foreach(var p in c.OutputPins) p.Reset(false);
            foreach(var child in c.SubChips) Clear(child);
        }

        internal void Restore()
        {
            FlushBit();
            if(chip.SlotView)
            {
                if(chip.SubChips.Length!=0 && chip.ClosedInputs!=null) chip.Template.Slots.Execute(chip,true);
                return;
            }
            if(chip.Closed) DefinitionCompiler.Expand(chip);
            long now=Simulator.simulationFrame;
            if(start<0 || restored==now || delay==1 && restored>=(Snapshot ? changes[cursor] : lastChange)) return;
            restored=now;
            live ??= new uint[chip.InputPins.Length];
            visible ??= new uint[chip.OutputPins.Length];
            for(int i=0;i<live.Length;i++) live[i]=chip.InputPins[i].State;
            for(int i=0;i<visible.Length;i++) visible[i]=chip.OutputPins[i].State;
            if(delay>1)
            {
                replay ??= new SnapshotReference(chip);
                // Start with the cold Z slice. Hidden gates may contain results
                // from an earlier inspection or from the fallback interpreter.
                foreach(var child in chip.SubChips) Clear(child);
            }
            long from=delay==1 ? now : Math.Max(start,now-table.historyTicks+1);
            for(long tick=from;;tick++)
            {
                int at=cursor;
                if(Snapshot) while(changes[at]>tick) at=(at+changes.Length-1)%changes.Length;
                var row=Snapshot ? history[at] : immediate;
                for(int i=0;i<live.Length;i++) chip.InputPins[i].State=row[i];
                if(delay==1) View.Run();
                else replay.Tick();
                if(tick==now) break;
            }
            for(int i=0;i<live.Length;i++) chip.InputPins[i].State=live[i];
            for(int i=0;i<visible.Length;i++) chip.OutputPins[i].State=visible[i];
        }
    }
}
