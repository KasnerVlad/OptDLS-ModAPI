// Appended to AluProbe.cs only in the experiment copy. One simulation writer.
// PublishView is serialized with RunBatch by Project.Boundary.
namespace DLS.Simulation
{
    static class AluMetrics
    {
        struct Snapshot { internal long completed,published,revision,serial; }
        static Snapshot last;
        static int sequence;
        static readonly Snapshot[] frames=new Snapshot[120000];
        static readonly int[] ids=new int[120000];
        internal static bool Active;
        static bool first;
        static long start,batch,steps,firstTime,feedback,observations;
        static int n;
        static readonly long[] ticks=new long[1600000];
        static readonly int[] lengths=new int[65];
        static long calls,bits,links,executed,bypass,transitions;
        internal static long Quiet,Boundaries;
        static long leafEnds,laterReady,tableEnds,marks,duplicate,next;
        static readonly int lower=Array.IndexOf(Environment.GetCommandLineArgs(),"-controlWindow")>=0 ? 947 : 949;

        internal static void Publish()
        {
            Interlocked.Increment(ref sequence);
            last.published=last.completed=Simulator.simulationFrame;
            last.revision=Simulator.Revision;
            last.serial++;
            Interlocked.Increment(ref sequence);
            if(Active) observations++;
        }

        internal static void Frame(int index)
        {
            int s;
            do
            {
                s=Volatile.Read(ref sequence);
                frames[index]=last;
                Thread.MemoryBarrier();
            } while((s&1)!=0 || Volatile.Read(ref sequence)!=s);
            ids[index]=Time.frameCount;
        }
        internal static string Values(int i)
        {
            var f=frames[i];
            return $"{ids[i]},{f.completed},{f.published},{f.revision},{f.serial}";
        }

        static void Counts(int sign)
        {
            var p=Simulator.Plan;
            calls+=sign*p.TransitionCalls;
            transitions+=sign*p.TransitionSteps;
            bits+=sign*p.BitSteps;
            executed+=sign*p.Executed;
            links+=sign*p.Links;
            bypass+=sign*p.Bypassed;
        }
        internal static void Before(int cursor,bool initial)
        {
            if(!Active && cursor==lower) { Counts(-1); Active=true; }
            if(Active && cursor==lower+6272) { Counts(1); Active=false; }
            first=initial;
            start=Stopwatch.GetTimestamp();
        }
        internal static void After(int done)
        {
            if(Active) { batch+=Stopwatch.GetTimestamp()-start; n+=done; }
            Interlocked.Increment(ref sequence);
            last.completed=Simulator.simulationFrame;
            Interlocked.Increment(ref sequence);
        }
        static int recorded;
        internal static void Tick(long stamp)
        {
            if(!Active) return;
            long elapsed=Stopwatch.GetTimestamp()-stamp;
            ticks[recorded++]=elapsed;
            steps+=elapsed;
            if(first) firstTime+=elapsed;
            first=false;
        }
        internal static void Mark(bool deferred,bool seen)
        {
            marks++;
            if(seen) duplicate++;
            if(deferred) next++;
        }
        internal static void Run(int count,long stamp,bool leaf,bool ready,bool table)
        {
            feedback+=Stopwatch.GetTimestamp()-stamp;
            lengths[count]++;
            if(leaf) leafEnds++;
            if(ready) laterReady++;
            if(table) tableEnds++;
        }
        internal static void Save(string folder)
        {
            Array.Sort(ticks,0,recorded);
            long p95=recorded==0 ? -1 : ticks[(recorded*95+99)/100-1];
            File.WriteAllLines(Path.Combine(folder,"metrics.csv"),new[]{
                "ticks,batch,step,first,p95,feedback,calls,transitions,bits,executed,links,bypass,quiet,marks,duplicates,next,boundaries,leafEnds,laterReady,tableEnds,observations",
                $"{n},{batch},{steps},{firstTime},{p95},{feedback},{calls},{transitions},{bits},{executed},{links},{bypass},{Quiet},{marks},{duplicate},{next},{Boundaries},{leafEnds},{laterReady},{tableEnds},{observations}"});
            File.WriteAllText(Path.Combine(folder,"lengths.csv"),string.Join(",",lengths));
        }
    }
}
