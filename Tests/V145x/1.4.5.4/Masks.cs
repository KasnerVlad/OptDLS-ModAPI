using System.Collections.Generic;
using System.IO;

namespace DLS.Simulation
{
    internal sealed partial class EventPlan
    {
        readonly Dictionary<(int,ulong),long> masks=new();
        long currentNew,currentDuplicate,nextNew,nextDuplicate;
        bool collecting;

        void InputMask(int leaf,ulong bits)
        {
            if(!collecting) return;
            masks.TryGetValue((leaf,bits),out long n);
            masks[(leaf,bits)]=n+1;
        }

        void InputRequest(int rank,bool later)
        {
            if(!collecting) return;
            if(later)
            {
                if(next.Contains(rank)) nextDuplicate++;
                else nextNew++;
            }
            else if(IsReady(rank)) currentDuplicate++;
            else currentNew++;
        }

        internal void BeginMasks(bool timed) => collecting=!timed;
        internal void SaveMasks(string folder)
        {
            if(!collecting) return;
            collecting=false;
            using var log=new StreamWriter(folder+"/masks.csv");
            log.WriteLine("leaf,mask,count");
            foreach(var row in masks)
                log.WriteLine($"{row.Key.Item1},{row.Key.Item2:x16},{row.Value}");
            File.WriteAllText(folder+"/requests.csv","current_new,current_duplicate,next_new,next_duplicate\n"+
                $"{currentNew},{currentDuplicate},{nextNew},{nextDuplicate}\n");
        }
    }
}
