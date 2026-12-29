using System.IO;

namespace DLS.Simulation
{
    internal sealed partial class EventPlan
    {
        internal static long TraceCopies;
        internal long TraceCalls,TraceTime,TraceBoundary;
        internal long TraceEdges,TraceSaved,TraceSubscribers;
        long marks,duplicates,deferred,portMarks;
        internal void StartRoutes()
        {
            TraceCopies=TraceCalls=TraceTime=TraceBoundary=marks=duplicates=deferred=portMarks=0;
            TraceEdges=TraceSaved=TraceSubscribers=0;
        }

        void TraceMark(int rank,bool later)
        {
            marks++;
            if(code[rank].Boundary) portMarks++;
            if(later) deferred++;
            if(later ? next.Contains(rank) : IsReady(rank)) duplicates++;
        }

        internal void EndRoutes(string folder,bool timed)
        {
            if(timed) return;
            int through=0,forks=0,driver=0,reverse=0,width=0,conflict=0,output=0,effect=0,orderStop=0,terminal=0;
            for(int i=0;i<codeCount;i++)
            {
                var op=code[i];
                if(!op.Boundary || op.Chip==root) continue;
                foreach(var pin in op.Write)
                {
                    if(!noCallbacks) { effect++; continue; }
                    if(order!=null) { orderStop++; continue; }
                    if(pin.numInputConnections!=1) { driver++; continue; }
                    if(pin.DrivesConflict) { conflict++; continue; }
                    if(pin.ConnectedTargetPins.Length==0) { output++; continue; }
                    if(pin.Through) through++;
                    if(pin.ConnectedTargetPins.Length>1) forks++;
                    foreach(var dest in pin.ConnectedTargetPins)
                    {
                        if(dest.Width!=pin.Width) width++;
                        else if(dest.Consumer<=i) reverse++;
                        else if(!code[dest.Consumer].Boundary) terminal++;
                    }
                }
            }
            int paths=0,mapBytes=0;
            // map size
            File.WriteAllText(Path.Combine(folder,"trace.csv"),
                "time,calls,copies,boundaries,marks,duplicates,deferred,port_marks,through,forks,driver,reverse,width,conflict,unused,effect,order,terminal,paths,map_bytes,edges,saved,subscribers\n"+
                $"{TraceTime},{TraceCalls},{TraceCopies},{TraceBoundary},{marks},{duplicates},{deferred},{portMarks},{through},{forks},{driver},{reverse},{width},{conflict},{output},{effect},{orderStop},{terminal},{paths},{mapBytes},{TraceEdges},{TraceSaved},{TraceSubscribers}\n");
        }
    }
}
