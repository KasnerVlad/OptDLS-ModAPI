using System.IO;
namespace DLS.Simulation
{
    internal static class Counters
    {
        internal static bool Active;
        internal static long Quiet,Operations,Delivery,DriverChanges,Replays;
        internal static readonly long[] Reasons=new long[5], Resolved=new long[4], Marks=new long[4];
        static readonly long[,] histogram=new long[65,65];
        static long ticks;
        static ulong trace=14695981039346656037UL;
        internal static void Leaf(ulong x,int capacity)
        {
            int n=0;
            while(x!=0){x&=x-1;n++;}
            histogram[capacity,n]++;
        }
        internal static void Tick(SimChip root,uint pcg)
        {
            ticks++;
            trace=unchecked((trace^pcg)*1099511628211UL);
            foreach(var p in root.OutputPins)trace=unchecked((trace^p.State)*1099511628211UL);
        }
        internal static void Save(string path)
        {
            using(var f=new StreamWriter(Path.Combine(path,"occupancy.csv")))
            {
                f.WriteLine("capacity,ready,visits");
                for(int c=1;c<=64;c++)
                for(int n=1;n<=c;n++)
                    if(histogram[c,n]!=0) f.WriteLine($"{c},{n},{histogram[c,n]}");
            }
            using(var f=new StreamWriter(Path.Combine(path,"events.csv")))
            {
                f.WriteLine("ticks,hash,quiet,operations,delivery,driver_updates,transient_wakes,random,dirty,skippable,transient,stable,resolved_conflict,resolved_change,resolved_prefix,resolved_same,now_new,now_again,next_new,next_again");
                f.WriteLine($"{ticks},{trace:x16},{Quiet},{Operations},{Delivery},{DriverChanges},{Replays},"+
                    string.Join(",",Reasons)+","+string.Join(",",Resolved)+","+string.Join(",",Marks));
            }
        }
    }
}
