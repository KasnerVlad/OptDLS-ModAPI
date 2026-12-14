using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;
using DLS.Description;
using DLS.Game;
using DLS.SaveSystem;
using UnityEngine;
using Debug=UnityEngine.Debug;

namespace DLS.Simulation
{
    internal static class DivProbe
    {
        static readonly string[] Args=Environment.GetCommandLineArgs();
        static string Arg(string flag)=>Args[Array.IndexOf(Args,flag)+1];
        static string Folder=>Arg("-divOut");
        internal static string Data=>Path.Combine(Folder,"scratch");
        internal static bool Changing=>true;
        const int Limit=131072;
        struct Sample { public int phase; public uint a,b,q,r,z; public long start,end; }
        static readonly Sample[] data=new Sample[Limit*2+6];
        static readonly int[] input={1709879095,129011908,1766514389,464257449,1494939095,489723824,717923841,1038623932};
        static readonly int[] output={1053854036,796525282,83422560,2062158230,108805645,1910786170,2098934799,402624556};
        static byte[] pairs;
        static int phase,index,n;
        static volatile bool done;
        static long opening,loaded,begin;
        static StreamWriter frames;
        static int minimum;
        static double duration;
        static bool saved;
        static double Seconds(long t)=>t/(double)Stopwatch.Frequency;

        public static void Open()
        {
            CultureInfo.CurrentCulture=CultureInfo.InvariantCulture;
            minimum=int.Parse(Arg("-pairsMin"));
            duration=double.Parse(Arg("-seconds"));
            pairs=File.ReadAllBytes(Arg("-preset"));
            Application.runInBackground=true;
            Main.SaveAndApplyAppSettings(new AppSettings{ResolutionX=1280,ResolutionY=720,fullscreenMode=FullScreenMode.Windowed});
            Application.targetFrameRate=120;
            const string name="32-bit Computer";
            var settings=Loader.LoadProjectDescription(name);
            settings.Prefs_SimPaused=false;
            settings.Prefs_SimTargetStepsPerSecond=1000000;
#if FORK
            settings.DeterministicSeed=1;
            settings.Propagation=PropagationModel.SimpleDLS;
            settings.Pace=SimulationPace.Unlimited;
            settings.ExperimentalPack64=true;
#endif
            Saver.SaveProjectDescription(settings);
            frames=new StreamWriter(Path.Combine(Folder,"frames.csv"));
            frames.WriteLine("time_s,rendered");
            opening=Stopwatch.GetTimestamp();
            Main.CreateOrLoadProject(name,"32-bit DivF");
            loaded=Stopwatch.GetTimestamp();
            Debug.Log("DIV_OPEN");
        }

        // Supply each logical tick independently, including the all-zero reset.
        public static void Before(SimChip root)
        {
            if(done)return;
            long now=Stopwatch.GetTimestamp();
            if(index==0)begin=now;
            if(n==0)
            {
                if(root.InputPins.Length!=8 || root.OutputPins.Length!=8)throw new Exception("Wrong project");
                for(int i=0;i<8;i++) if(root.InputPins[i].ID!=input[i] || root.OutputPins[i].ID!=output[i])
                    throw new Exception("Wrong pin order "+i);
            }
            ref var row=ref data[n];
            row.start=now;
            row.phase=phase;
            if((index&1)==0)
            {
                if(phase==2){row.a=uint.MaxValue;row.b=1;}
                else
                {
                    int offset=phase==0?pairs.Length-24+index*4:index*4;
                    row.a=BitConverter.ToUInt32(pairs,offset);
                    row.b=BitConverter.ToUInt32(pairs,offset+4);
                }
            }
            for(int i=0;i<4;i++)
            {
                root.InputPins[i].State=(byte)(row.a>>(24-8*i));
                root.InputPins[4+i].State=(byte)(row.b>>(24-8*i));
            }
        }
        public static void After(SimChip root)
        {
            if(done)return;
            ref var row=ref data[n++];
            row.end=Stopwatch.GetTimestamp();
            for(int i=0;i<4;i++)
            {
                uint r=root.OutputPins[i].State,q=root.OutputPins[4+i].State;
                row.z|=(q|r)>>16;
                row.r=(row.r<<8)|(byte)r;
                row.q=(row.q<<8)|(byte)q;
            }
            index++;
            if(phase==0?index==6:index==Limit || ((index&1)==0 && index>=2*minimum && Seconds(row.end-begin)>=duration))
            {
                index=0;
                if(++phase==3)done=true;
            }
        }

        public static void Frame()
        {
            if(saved)return;
            long now=Stopwatch.GetTimestamp();
            frames.WriteLine($"{Seconds(now-opening):F7},{Time.renderedFrameCount}");
            if(!done && Seconds(now-opening)<300)return;
            saved=true;
            frames.Dispose();
            if(!done){Debug.LogError("DIV_TIMEOUT"); Application.Quit(1);return;}
            Main.ActiveProject.NotifyExit();
            using(var csv=new StreamWriter(Path.Combine(Folder,"ticks.csv")))
            {
                csv.WriteLine("phase,start_s,end_s,a,b,quotient,remainder,z");
                for(int i=0;i<n;i++)
                {
                    ref var x=ref data[i];
                    csv.WriteLine($"{x.phase},{Seconds(x.start-opening):F7},{Seconds(x.end-opening):F7},{x.a},{x.b},{x.q},{x.r},{x.z}");
                }
            }
            File.WriteAllText(Path.Combine(Folder,"device.txt"),$"{Application.unityVersion} {SystemInfo.processorType} {SystemInfo.graphicsDeviceName} {SystemInfo.graphicsDeviceType} {Screen.width}x{Screen.height} frequency={Stopwatch.Frequency} load_return={Seconds(loaded-opening):F6} peak_working_set={Process.GetCurrentProcess().PeakWorkingSet64}");
            Debug.Log("DIV_OK");
            Application.Quit();
        }
    }
}
