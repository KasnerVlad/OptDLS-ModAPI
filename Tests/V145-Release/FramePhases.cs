#if SIM_TEST
namespace DLS.Simulation
{
    using System;
    using System.Diagnostics;
    using System.IO;
    using System.Collections.Generic;
    using System.Runtime.InteropServices;
    using UnityEngine.LowLevel;

    // Test copy only. Place timestamps before Unity player loop systems.
    // CPU time is reported per main-thread frame, not per system. Windows
    // accounts this coarsely, so a single zero does not prove descheduling.
    internal static class FramePhases
    {
        [DllImport("kernel32.dll")] static extern IntPtr GetCurrentThread();
        [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
        [DllImport("kernel32.dll")] static extern bool GetThreadTimes(IntPtr thread, out long creation, out long exit, out long kernel, out long user);
        struct Window
        {
            internal int frame, phase, system;
            internal long begin, end, cpu, longest;
        }
        static readonly Window[] windows=new Window[100000];
        static readonly List<string> systems=new();
        static IntPtr thread;
        static uint tid;
        static int index, previous, currentFrame, phase, longestId;
        static long last, begin, cpuStart, longest;
        static long Cpu()
        {
            if(!GetThreadTimes(thread,out _,out _,out long kernel,out long user))
                throw new InvalidOperationException("Thread time unavailable");
            return kernel+user;
        }
        static void Mark(int id)
        {
            long now=Stopwatch.GetTimestamp();
            if(last!=0 && now-last>longest) { longest=now-last; longestId=previous; }
            previous=id;
            last=now;
        }
        internal static void Begin(int frame,int mode)
        {
            Mark(0);
            long cpu=Cpu();
            if(begin!=0)
            {
                if(index>=windows.Length) throw new InvalidDataException("Timing buffer full");
                windows[index++]=new Window { frame=currentFrame, phase=phase, system=longestId,
                    begin=begin,end=last,cpu=cpu-cpuStart,longest=longest };
            }
            currentFrame=frame;
            phase=mode;
            longest=0;
            begin=last;
            cpuStart=cpu;
        }
        internal static void End() => Mark(1);

        static void Insert(ref PlayerLoopSystem parent)
        {
            if(parent.subSystemList==null) return;
            var revised=new List<PlayerLoopSystem>();
            foreach(var entry in parent.subSystemList)
            {
                var child=entry;
                int id=systems.Count;
                systems.Add(child.type?.FullName ?? "native");
                revised.Add(new PlayerLoopSystem {type=typeof(FramePhases),updateDelegate=()=>Mark(id)});
                Insert(ref child);
                revised.Add(child);
            }
            parent.subSystemList=revised.ToArray();
        }
        internal static void Install()
        {
            systems.Add("UnityMain.Update");
            systems.Add("UnityMain.AfterRecord");
            thread=GetCurrentThread();
            tid=GetCurrentThreadId();
            var loop=PlayerLoop.GetCurrentPlayerLoop();
            Insert(ref loop);
            PlayerLoop.SetPlayerLoop(loop);
        }
        internal static void Save(string dir)
        {
            double ms=1000d/Stopwatch.Frequency;
            using var output=new StreamWriter(Path.Combine(dir,"phases.csv"));
            output.WriteLine("frame,phase,thread,begin,end,frequency,ms,cpu_ms,longest_ms,system");
            for(int i=0;i<index;i++)
            {
                var r=windows[i];
                output.WriteLine($"{r.frame},{r.phase},{tid},{r.begin},{r.end},{Stopwatch.Frequency},{(r.end-r.begin)*ms:F4},{r.cpu*.0001:F4},{r.longest*ms:F4},{systems[r.system]}");
            }
        }
    }
}
#endif
