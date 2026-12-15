using System;
using System.IO;
using System.Diagnostics;
using System.Globalization;
using System.Threading;
using DLS.Description;
using DLS.Game;
using DLS.SaveSystem;
using UnityEngine;
using Debug=UnityEngine.Debug;

namespace DLS.Simulation
{
    internal static class AluProbe
    {
        static readonly string[] Args=Environment.GetCommandLineArgs();
        static readonly string Folder=Args[Array.IndexOf(Args,"-aluOut")+1];
        internal static string Data=>Path.Combine(Folder,"scratch");
        struct Step { public int ticks,clock,mark; public uint controls,address,value,op; }
        struct Row {
            public int index;
            public long time,tick;
            public uint va,vz,addr,flags,a,b,reg,grid,addrLatch,dataLatch,result,raw,ok,pc,z;
        }
        static Step[] program;
        static Row[] rows;
        static SimChip a,b,result,alu,grid,reg,addrLatch,dataLatch,pc;
        static int cursor,left,written;
        static volatile bool finished;
        static long start,begin;
        static string error;
        static long[] frames=new long[120000];
        static int[] renders=new int[120000];
        static int count;
        public static void Open()
        {
            CultureInfo.CurrentCulture=CultureInfo.InvariantCulture;
            var lines=File.ReadAllLines(Path.Combine(Folder,"program.csv"));
            program=new Step[lines.Length-1];
            int marks=0;
            for(int i=0;i<program.Length;i++)
            {
                var f=lines[i+1].Split(',');
                program[i]=new Step {ticks=int.Parse(f[0]),clock=int.Parse(f[1]),controls=uint.Parse(f[2]),address=uint.Parse(f[3]),value=uint.Parse(f[4]),op=uint.Parse(f[5]),mark=int.Parse(f[6])};
                if(program[i].mark!=0) marks++;
            }
            rows=new Row[marks];
            Application.runInBackground=true;
            Application.targetFrameRate=120;
            Main.SaveAndApplyAppSettings(new AppSettings{ResolutionX=1280,ResolutionY=720,fullscreenMode=FullScreenMode.Windowed});
            const string name="32-bit Computer";
            var s=Loader.LoadProjectDescription(name);
            s.Prefs_SimPaused=false;
            s.DeterministicSeed=1;
            s.Pace=SimulationPace.Unlimited;
            s.Propagation=PropagationModel.SimpleDLS;
            s.ExperimentalPack64=true;
            s.Prefs_SimStepsPerClockTick=250;
            Saver.SaveProjectDescription(s);
            start=Stopwatch.GetTimestamp();
            Main.CreateOrLoadProject(name,"32-bit ALU&Reg");
        }
        static void Put(SimPin[] p,int i,uint v)
        {
            for(int j=0;j<4;j++)p[i+j].State=(byte)(v>>(24-8*j));
        }
        static uint Get(SimPin[] p,int i=0,int shift=0)
        {
            uint v=0;
            for(int j=0;j<4;j++) v=(v<<8)|((p[i+j].State>>shift)&255);
            return v;
        }
        internal static int Run(SimChip root,SimAudio audio,int limit,ref int stop)
        {
            if(finished) {Thread.Sleep(1);return 0;}
            int done=0;
            long t=Stopwatch.GetTimestamp();
            try
            {
                var p=root.InputPins;
                if(begin==0)
                {
                    if(p.Length!=54 || p[53].ID!=1899420425 || p[0].ID!=723343264)
                        throw new InvalidDataException("Input order");
                    SimChip Find(int id)=>Array.Find(root.SubChips,x=>x.ID==id)??throw new InvalidDataException(id.ToString());
                    a=Find(1523789063); b=Find(1930508829); result=Find(1143311564); alu=Find(1355630632);
                    reg=Find(421187518); grid=Find(584842246); addrLatch=Find(2069473765); dataLatch=Find(1084882151); pc=Find(833209077);
                    foreach(var pin in p)pin.State=0;
                    begin=Stopwatch.GetTimestamp();
                }
                while(done<limit && done<256)
                {
                    ref Step s=ref program[cursor];
                    if(left==0)
                    {
                        left=s.ticks;
                        p[0].State=(uint)s.clock;
                        for(int j=0;j<32;j++)p[j+18].State=(s.controls>>j)&1;
                        Put(p,4,s.address); Put(p,9,s.value);
                        p[53].State=s.op;
                    }
                    int n=Simulator.RunBatch(root,null,audio,Math.Min(left,Math.Min(256,limit)-done),ref stop);
                    done+=n; left-=n;
                    if(left==0)
                    {
                        if(s.mark!=0)
                        {
                            var output=root.OutputPins;
                            rows[written++]=new Row {index=cursor,time=Stopwatch.GetTimestamp()-begin,tick=Simulator.simulationFrame,
                                va=Get(output),vz=Get(output,0,16),addr=Get(output,5),flags=output[10].State,
                                a=Get(a.OutputPins),b=Get(b.OutputPins),reg=Get(reg.OutputPins),grid=Get(grid.OutputPins),
                                addrLatch=addrLatch.OutputPins[0].State,dataLatch=Get(dataLatch.OutputPins),
                                result=Get(result.OutputPins),raw=Get(alu.OutputPins,3),ok=alu.OutputPins[0].State,
                                pc=Get(pc.OutputPins),z=Get(result.OutputPins,0,16)};
                        }
                        if(++cursor==program.Length){finished=true;break;}
                    }
                    if(n==0 || Volatile.Read(ref stop)!=0 || Simulator.BatchTimeExpired(t))break;
                }
            }
            catch(Exception e){error=e.ToString();finished=true;}
            return done;
        }
        public static void Frame()
        {
            long t=Stopwatch.GetTimestamp();
            if(count<frames.Length){frames[count]=t;renders[count++]=Time.renderedFrameCount;}
            if(!finished && t-start<300L*Stopwatch.Frequency)return;
            Main.ActiveProject.NotifyExit();
            if(error!=null || !finished){Debug.LogError(error??"timeout");Application.Quit(1);return;}
            using(var f=new StreamWriter(Path.Combine(Folder,"samples.csv")))
            {
                f.WriteLine("step,stamp,tick,value,z,address,flags,a,b,reg,grid,regAddr,regData,result,raw,success,pc,resultZ");
                foreach(var x in rows)f.WriteLine($"{x.index},{x.time},{x.tick},{x.va},{x.vz},{x.addr},{x.flags},{x.a},{x.b},{x.reg},{x.grid},{x.addrLatch},{x.dataLatch},{x.result},{x.raw},{x.ok},{x.pc},{x.z}");
            }
            using(var f=new StreamWriter(Path.Combine(Folder,"frames.csv")))
            {
                f.WriteLine("stamp,rendered");
                for(int i=0;i<count;i++)f.WriteLine($"{frames[i]-begin},{renders[i]}");
            }
            File.WriteAllText(Path.Combine(Folder,"device.txt"),$"{Stopwatch.Frequency} {Application.unityVersion} {SystemInfo.processorType} {SystemInfo.graphicsDeviceName} {SystemInfo.graphicsDeviceType} {Screen.width}x{Screen.height}");
            Debug.Log("ALU_OK");
            Application.Quit();
        }
    }
}
