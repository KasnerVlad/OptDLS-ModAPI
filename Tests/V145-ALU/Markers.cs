using System;
using System.Diagnostics;
using System.Collections.Generic;
using System.IO;

namespace DLS.Simulation
{
    internal static class Marks
    {
        internal class Group
        {
            internal string Name;
            internal long Calls, Changed, Deliver, Eval, Forward, Wires, MarkNow, MarkNext, Kernel, Inputs, Ranks;
        }
        internal class Slice
        {
            internal long Count, Total, Init, Input, Timers, Buses, Queue, Ops, Links, Quiet, Skipped, Full, Partial;
        }
        internal static readonly Dictionary<string,Group> Groups=new();
        internal static Group ActiveGroup;
        internal static Slice ActiveSlice;
        static readonly Slice[] slices=new Slice[10];
        static readonly string[] offsets={"first","second","3-4","5-16","17+"};
        internal static bool Detail,Enabled,Inside;
        static int half,offset,gc;
        static long stamp,start,ops,links,quiet,skip,full,partial,simulated,batchStamp,calls,duration,publish,publications,initialTime;
        static long overhead;
        internal static long Now()=>Stopwatch.GetTimestamp();
        internal static void Init(string path)
        {
            string mode=File.ReadAllText(Path.Combine(path,"mode.txt")).Trim();
            Detail=mode=="fine";
            Enabled=mode!="off";
            for(int i=0;i<slices.Length;i++)slices[i]=new Slice();
            for(int i=0;i<200000;i++){long t=Now();overhead+=Now()-t;}
        }
        internal static void Batch(int cursor,int size,int left,int clock,int length)
        {
            if(!Enabled)return;
            if(cursor==53 && Groups.Count==0) Simulator.Plan.LabelOps();
            // 53 initialization rows and 8 mixed iterations. End before readback.
            bool active=cursor>=949 && cursor<length-56;
            if(active && !Inside)
            {
                gc=GC.CollectionCount(0);
                initialTime=Now();
                Inside=true;
            }
            if(!active && Inside)
            {
                duration=Now()-initialTime;
                gc=GC.CollectionCount(0)-gc;
                Inside=false;
            }
            if(!Inside)return;
            half=clock;
            offset=size-left;
            calls++;
            batchStamp=Now();
        }
        internal static void EndBatch()
        {
            if(Inside) simulated+=Now()-batchStamp;
        }
        internal static void Publication(long t)
        {
            if(Inside){publish+=Now()-t;publications++;}
        }
        internal static void BeginStep(EventPlan p)
        {
            if(!Inside)return;
            int k=offset++;
            ActiveSlice=slices[5*half+(k==0?0:k==1?1:k<4?2:k<16?3:4)];
            ops=p.Executed;links=p.Links;quiet=p.QuietTicks;skip=p.SkippedLinks;
            full=p.Full;partial=p.Partial;
            start=stamp=Now();
        }
        internal static void Split(int part)
        {
            if(!Inside)return;
            long t=Now(),delta=t-stamp;
            switch(part)
            {
                case 0:ActiveSlice.Init+=delta;break;
                case 1:ActiveSlice.Input+=delta;break;
                case 2:ActiveSlice.Timers+=delta;break;
                case 3:ActiveSlice.Buses+=delta;break;
                case 4:ActiveSlice.Queue+=delta;break;
            }
            stamp=t;
        }
        internal static void EndStep(EventPlan p)
        {
            if(!Inside)return;
            var s=ActiveSlice;
            s.Total+=Now()-start;
            s.Count++;s.Ops+=p.Executed-ops;s.Links+=p.Links-links;
            s.Quiet+=p.QuietTicks-quiet;s.Skipped+=p.SkippedLinks-skip;
            s.Full+=p.Full-full;s.Partial+=p.Partial-partial;
        }
        internal static void Save(string path)
        {
            using(var f=new StreamWriter(Path.Combine(path,"markers.csv")))
            {
                f.WriteLine("clock,offset,ticks,total,init,inputs,calendar,buses,drain,other,executed,links,quiet,skipped,full,partial");
                for(int i=0;i<slices.Length;i++){
                    var s=slices[i];
                    f.WriteLine($"{i/5},{offsets[i%5]},{s.Count},{s.Total},{s.Init},{s.Input},{s.Timers},{s.Buses},{s.Queue},{s.Total-s.Init-s.Input-s.Timers-s.Buses-s.Queue},{s.Ops},{s.Links},{s.Quiet},{s.Skipped},{s.Full},{s.Partial}");
                }
            }
            using(var f=new StreamWriter(Path.Combine(path,"events.csv")))
            {
                f.WriteLine("owner_id,owner,kind,definition,calls,delivery_only,changed_outputs,links,immediate_marks,deferred_marks,evaluate,forward,native_inputs,native_kernel,native_ranks");
                foreach(var g in Groups.Values)
                    if(g.Calls>0) f.WriteLine($"{g.Name},{g.Calls},{g.Deliver},{g.Changed},{g.Wires},{g.MarkNow},{g.MarkNext},{g.Eval},{g.Forward},{g.Inputs},{g.Kernel},{g.Ranks}");
            }
            File.WriteAllText(Path.Combine(path,"timing.csv"),"frequency,wall,batches,batch_time,publications,publish_time,gc,paired_timer_total,calibration_count\n"+
                $"{Stopwatch.Frequency},{duration},{calls},{simulated},{publications},{publish},{gc},{overhead},200000\n");
        }
    }
    internal sealed partial class EventPlan
    {
        internal void LabelOps()
        {
            var owners=new Dictionary<SimChip,SimChip>();
            void Walk(SimChip c,SimChip owner)
            {
                owners[c]=owner;
                foreach(var child in c.SubChips)Walk(child,owner);
            }
            owners[root]=root;
            foreach(var child in root.SubChips)Walk(child,child);
            string Label(SimChip c)=>(c.Template?.Source?.Name??c.ChipType.ToString()).Replace(","," ");
            foreach(var op in code)
            {
                var c=op.Chip??root;
                var owner=owners[c];
                string kind=op.Boundary?"boundary":op.Region!=null?"table":op.Native!=null?"native":"builtin";
                string key=$"{owner.ID},{Label(owner)},{kind},{Label(c)}";
                if(!Marks.Groups.TryGetValue(key,out var group))Marks.Groups[key]=group=new Marks.Group{Name=key};
                op.Stats=group;
            }
        }
    }
}
