#if SIM_TEST
namespace DLS.Simulation
{
    using System;
    using System.Diagnostics;
    using System.IO;
    using System.Runtime.InteropServices;
    using System.Threading;

    // Diagnostic Player only. Process page faults include soft faults.
    // Page reads and pages input are system-wide rates, not process attribution.
    internal static class PageProbe
    {
        [StructLayout(LayoutKind.Sequential)]
        struct Status
        {
            internal uint Size,Load;
            internal ulong Total,Available,Limit,CommitFree,Virtual,VirtualFree,Extra;
        }
        [StructLayout(LayoutKind.Sequential)]
        struct ProcessInfo
        {
            internal uint Size,Faults;
            internal UIntPtr Peak,Working,PagedPeak,Paged,UnpagedPeak,Unpaged,Swap,PeakSwap;
        }
        [StructLayout(LayoutKind.Sequential)]
        struct IoStats { internal ulong Reads,Writes,Other,ReadBytes,WriteBytes,OtherBytes; }
        [StructLayout(LayoutKind.Explicit)]
        struct Value
        {
            [FieldOffset(0)] internal uint Status;
            [FieldOffset(8)] internal double Rate;
        }
        [DllImport("kernel32.dll")] static extern bool GlobalMemoryStatusEx(ref Status status);
        [DllImport("kernel32.dll")] static extern IntPtr GetCurrentProcess();
        [DllImport("psapi.dll")] static extern bool GetProcessMemoryInfo(IntPtr process,ref ProcessInfo info,uint size);
        [DllImport("kernel32.dll")] static extern bool GetProcessIoCounters(IntPtr process,out IoStats io);
        [DllImport("pdh.dll",ExactSpelling=true)] static extern uint PdhOpenQueryW(IntPtr source,IntPtr data,out IntPtr query);
        [DllImport("pdh.dll",ExactSpelling=true,CharSet=CharSet.Unicode)] static extern uint PdhAddEnglishCounterW(IntPtr q,string path,IntPtr user,out IntPtr handle);
        [DllImport("pdh.dll")] static extern uint PdhCollectQueryData(IntPtr q);
        [DllImport("pdh.dll")] static extern uint PdhGetFormattedCounterValue(IntPtr h,uint format,IntPtr type,out Value value);
        [DllImport("pdh.dll")] static extern uint PdhCloseQuery(IntPtr q);
        struct Sample
        {
            internal long stamp;
            internal uint load, faults;
            internal ulong free,working,read;
            internal double reads,pages;
        }
        static readonly Sample[] data=new Sample[24000];
        static int count;
        static Thread worker;
        static readonly ManualResetEvent finish=new ManualResetEvent(false);
        static string error;
        static double Rate(IntPtr handle)
        {
            if(handle==IntPtr.Zero || PdhGetFormattedCounterValue(handle,0x200,IntPtr.Zero,out var v)!=0 || v.Status>1) return -1;
            return v.Rate;
        }
        static void SampleLoop()
        {
            IntPtr query=IntPtr.Zero;
            try
            {
                var process=GetCurrentProcess();
                var ram=new Status { Size=(uint)Marshal.SizeOf<Status>() };
                var counters=new ProcessInfo { Size=(uint)Marshal.SizeOf<ProcessInfo>() };
                IntPtr reads=IntPtr.Zero, pages=IntPtr.Zero;
                if(PdhOpenQueryW(IntPtr.Zero,IntPtr.Zero,out query)==0)
                {
                    if(PdhAddEnglishCounterW(query,@"\Memory\Page Reads/sec",IntPtr.Zero,out reads)!=0) reads=IntPtr.Zero;
                    if(PdhAddEnglishCounterW(query,@"\Memory\Pages Input/sec",IntPtr.Zero,out pages)!=0) pages=IntPtr.Zero;
                }
                while(count<data.Length && !finish.WaitOne(125))
                {
                    bool ok=query!=IntPtr.Zero && PdhCollectQueryData(query)==0;
                    if(!GlobalMemoryStatusEx(ref ram) || !GetProcessMemoryInfo(process,ref counters,counters.Size) ||
                        !GetProcessIoCounters(process,out var io)) throw new IOException("Process counters unavailable");
                    data[count++]=new Sample { stamp=Stopwatch.GetTimestamp(),load=ram.Load,free=ram.Available,
                        faults=counters.Faults,working=counters.Working.ToUInt64(),read=io.ReadBytes,
                        reads=ok?Rate(reads):-1,pages=ok?Rate(pages):-1 };
                }
            }
            catch(Exception ex) { error=ex.Message; }
            finally { if(query!=IntPtr.Zero) PdhCloseQuery(query); }
        }
        internal static void Start()
        {
            worker=new Thread(SampleLoop){IsBackground=true,Name="Test memory counters"};
            worker.Start();
        }
        internal static void Save(string dir)
        {
            finish.Set();
            worker.Join();
            if(error!=null) UnityEngine.Debug.LogWarning(error);
            using var csv=new StreamWriter(Path.Combine(dir,"memory.csv"));
            csv.WriteLine("stamp,load,free_bytes,working_bytes,process_faults,process_read_bytes,system_page_reads_s,system_pages_input_s");
            for(int i=0;i<count;i++)
            {
                var row=data[i];
                csv.WriteLine($"{row.stamp},{row.load},{row.free},{row.working},{row.faults},{row.read},{row.reads:F3},{row.pages:F3}");
            }
        }
    }
}
#endif
