// Appended only to the isolated ALU benchmark Player.
namespace DLS.Simulation
{
    internal sealed partial class EventPlan
    {
        // All schedules run the same input program. Switch only between ticks.
        // Adjacent 28-step operations alternate AB/BA. The second process
        // inverts all choices, so each interval is sampled in both modes.
        internal static class FeedbackProbe
        {
            struct Sample
            {
                internal long Time,Calls,Steps,Bits,Executed,Links,Groups;
                internal uint Pcg;
                internal int Mode;
            }
            static readonly string[] Args=System.Environment.GetCommandLineArgs();
            static readonly bool flip=System.Array.IndexOf(Args,"-flipFeedback")>=0;
            static readonly bool reverse=System.Array.IndexOf(Args,"-reverseFeedback")>=0;
            static Sample[] samples;
            static (Op op,int end)[] saved;
            static bool active=true;
            static int tableSlots,loopSlots,binarySlots;
            static int compiled,segments,size;
            static Sample previous;
            internal static void Init(int n) => samples=new Sample[n];
            internal static void Select(int cursor)
            {
                var plan=Simulator.Plan;
                if(cursor==1)
                {
                    size=plan.Count;
                    var marked=new System.Collections.Generic.List<(Op,int)>();
                    var sizes=new System.Collections.Generic.Dictionary<int,int>();
                    foreach(var op in plan.code)
                    {
                        int id=plan.Graph.ComponentOf(op.GraphId);
                        sizes.TryGetValue(id,out int count);
                        sizes[id]=count+1;
                    }
                    foreach(var op in plan.code)
                    {
                        if(sizes[plan.Graph.ComponentOf(op.GraphId)]>1)
                        {
                            loopSlots++;
                            if(op.BitTable>=0 && !op.Write[0].DrivesConflict) binarySlots++;
                        }
                        if(op.FeedbackEnd==0) continue;
                        marked.Add((op,op.FeedbackEnd));
                        compiled++;
                        if(op.Region!=null) tableSlots++;
                        if(op.FeedbackEnd==op.Rank+1) segments++;
                    }
                    saved=marked.ToArray();
                }
                bool enable=true;
                if(flip && cursor>=949)
                {
                    int block=(cursor-949)/28;
                    enable=(((block^(block>>1))&1)==0)^reverse;
                    if(active!=enable)
                    {
                        foreach(var pair in saved) pair.op.FeedbackEnd=enable ? pair.end : 0;
                        active=enable;
                    }
                }
                samples[cursor].Mode=(enable && FeedbackPrograms) ? 1 : 0;
            }
            internal static void Record(int cursor,long elapsed,bool completed)
            {
                ref Sample current=ref samples[cursor];
                current.Time+=elapsed;
                if(!completed) return;
                var p=Simulator.Plan;
                current.Calls=p.TransitionCalls-previous.Calls;
                current.Steps=p.TransitionSteps-previous.Steps;
                current.Bits=p.BitSteps-previous.Bits;
                current.Executed=p.Executed-previous.Executed;
                current.Links=p.Links-previous.Links;
                current.Groups=p.GroupLanes-previous.Groups;
                current.Pcg=Simulator.Pcg;
                previous=new Sample { Calls=p.TransitionCalls, Steps=p.TransitionSteps,
                    Bits=p.BitSteps, Executed=p.Executed, Links=p.Links, Groups=p.GroupLanes };
            }
            internal static void Save(string folder)
            {
                using var file=new System.IO.StreamWriter(System.IO.Path.Combine(folder,"feedback.csv"));
                file.WriteLine("cursor,mode,elapsed,pcg,calls,steps,bits,executed,links,lanes,ops,compiled,segments,lut,loop_slots,eligible_bits");
                for(int i=0;i<samples.Length;i++)
                {
                    var s=samples[i];
                    file.WriteLine($"{i},{s.Mode},{s.Time},{s.Pcg},{s.Calls},{s.Steps},{s.Bits},{s.Executed},{s.Links},{s.Groups},{size},{compiled},{segments},{tableSlots},{loopSlots},{binarySlots}");
                }
            }
        }
    }
}
