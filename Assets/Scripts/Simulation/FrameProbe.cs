#if SIM_TEST
using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using DLS.Description;
using DLS.Game;
using DLS.SaveSystem;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace DLS.Simulation
{
    // Runs the actual Unity scene and both UI sections. Only a disposable
    // project copy is used for preferences, cached programs and save files.
    internal static class FrameProbe
    {
        static readonly string[] Args=Environment.GetCommandLineArgs();
        static readonly int Index=Array.IndexOf(Args,"-frameTest");
        static int realTimeSeconds=10;
        static int inputRate=8;
        static bool waitForPlan;
        static long planReady;
        static long restoreTime;
        static int restores;
        internal static void ViewRestored(long start)
        {
            restoreTime+=Stopwatch.GetTimestamp()-start;
            restores++;
        }
        static int unlimitedSeconds=10;
        static bool unlimitedTrial=Array.IndexOf(Args,"-unlimitedTrial")>=0;
        static int Duration => phase==3 ? unlimitedSeconds : phase==0 ? 4 : phase==2 ? realTimeSeconds : 10;
        internal static bool Enabled => Index>=0;
        static string Folder => Path.GetFullPath(Args[Index+1]);
        internal static string DataPath => Path.Combine(Folder,"scratch");
        static readonly string[] Names={"Paused","RealTime1000","RealTime20000","Unlimited"};
        static StreamWriter csv;
        static long waitStart,waiting,previous,phaseStart,stamp,tick,updateStart,previousEnd;
        internal static void BeginUpdate() => updateStart=Stopwatch.GetTimestamp();
        static int phase,inputIndex;
        static long published;
        static uint firstPin;
        static bool finished,ready;
        static readonly bool OpeningOnly=Array.IndexOf(Args,"-openingOnly")>=0;
        static int reopen;
        static long openStart,loaded,firstFrame;
        static int loadingFrames;
        static long accepted, echoed, prepared, stepTick;
        static uint requested;
        static bool openingDone;
        static long chips,pinCount,bindings,routes,readBytes;

        // Optional measurement without per-frame string formatting or file I/O.
        // Drive and Latched run under Project.Boundary. A superseded level that
        // the simulator never sampled stays explicitly unobserved in the CSV.
        struct Command
        {
            internal long Sent, Applied, FirstTick, Visible;
            internal uint Value;
        }
        struct Sample
        {
            internal int Phase, Frame, Rendered, Input, Restores, Collections;
            internal long Tick, Published;
            internal uint Pin;
            internal double Seconds, Interval, Wait, Restore, Fps, Outside, Update, ToDrive;
            internal void Write() => csv.WriteLine($"{Names[Phase]},{Seconds:F6},{Frame},{Rendered},{Tick},{Interval:F4},{Wait:F4},{Input},{Published},{Pin},{Restores},{Restore:F4},{Fps:F2},{Collections},{Outside:F4},{Update:F4},{ToDrive:F4}");
        }
        static Command[] commands;
        static Sample[] samples;
        static int sent, latched, visible, recorded;

        internal static void Latched(SimPin[] pins,long completed)
        {
            if(latched==sent) return;
            ref Command cmd=ref commands[sent-1];
            if(pins.Length==0 || pins[0].State!=cmd.Value) throw new InvalidDataException("Input latch mismatch");
            cmd.Applied=Stopwatch.GetTimestamp();
            cmd.FirstTick=completed+1;
            latched=sent;
        }
        static void WriteLatency()
        {
            using var stream=new StreamWriter(Path.Combine(Folder,"latency.csv"));
            stream.WriteLine("sequence,value,requested_at,latched_at,first_tick,first_published_frame_at,frequency");
            for(int i=0;i<sent;i++)
            {
                ref var c=ref commands[i];
                stream.WriteLine($"{i+1},{c.Value},{c.Sent},{c.Applied},{c.FirstTick},{c.Visible},{Stopwatch.Frequency}");
            }
        }

        public static void Open(AudioState audio)
        {
            CultureInfo.CurrentCulture=CultureInfo.InvariantCulture;
            EventPlan.Advance=Array.IndexOf(Args,"-serialPcg")<0;
            EventPlan.InputEvents=Array.IndexOf(Args,"-noInputs")<0;
            EventPlan.EventBuses=Array.IndexOf(Args,"-noBuses")<0;
            EventPlan.Quiet=Array.IndexOf(Args,"-noQuiet")<0;
            int end=Array.IndexOf(Args,"-frameUnlimitedSeconds");
            if(end>=0) unlimitedSeconds=Math.Max(10,int.Parse(Args[end+1]));
            int duration=Array.IndexOf(Args,"-frameRealTimeSeconds");
            if(duration>=0) realTimeSeconds=Math.Max(10,int.Parse(Args[duration+1]));
            int rate=Array.IndexOf(Args,"-frameInputHz");
            if(rate>=0) inputRate=Math.Max(0,Math.Min(120,int.Parse(Args[rate+1])));
            Application.runInBackground=true;
            Application.targetFrameRate=120;
            string source=Args[Index+2];
            const string name="32-bit Computer";
            int selected=Array.IndexOf(Args,"-frameChip");
            string chip=selected>=0?Args[selected+1]:"32-bit ALU&Reg";
            waitForPlan=selected>=0 && !OpeningOnly;
            File.WriteAllText(Path.Combine(Folder,"stimulus.txt"),$"{chip}\ninputHz={inputRate}\n");
            Directory.CreateDirectory(SavePaths.GetChipsPath(name));
            foreach(string path in Directory.GetFiles(Path.Combine(source,"Chips"),"*.json"))
                File.Copy(path,Path.Combine(SavePaths.GetChipsPath(name),Path.GetFileName(path)),true);
            File.Copy(Path.Combine(source,SavePaths.ProjectFileName),SavePaths.GetProjectDescriptionPath(name),true);
            var settings=Loader.LoadProjectDescription(name);
            settings.Prefs_SimPaused=true;
            settings.Pace=SimulationPace.RealTime;
            settings.Prefs_SimTargetStepsPerSecond=1000;
            Saver.SaveProjectDescription(settings);
            Main.audioState=audio;
            Main.SaveAndApplyAppSettings(new AppSettings{ResolutionX=1280,ResolutionY=720,fullscreenMode=FullScreenMode.Windowed});
            openStart=Stopwatch.GetTimestamp();
            Main.CreateOrLoadProject(name,chip);
            loaded=Stopwatch.GetTimestamp();
            if(Main.ActiveProject.ViewedChip.ChipName!=chip) throw new InvalidDataException(chip);
            File.WriteAllText(Path.Combine(Folder,"device.txt"),$"{Application.unityVersion} {SystemInfo.processorType} {SystemInfo.graphicsDeviceName} {SystemInfo.graphicsDeviceType} {settings.Propagation} pack={settings.ExperimentalPack64} seed={settings.DeterministicSeed} clock={settings.Prefs_SimStepsPerClockTick}");
            csv=new StreamWriter(Path.Combine(Folder,"frames.csv"));
            if(Array.IndexOf(Args,"-latency")>=0)
            {
                commands=new Command[(unlimitedSeconds+realTimeSeconds+30)*128];
                samples=new Sample[commands.Length*2];
            }
            csv.WriteLine("phase,elapsed_s,frame,rendered,tick,interval_ms,lock_wait_ms,input,published,first_pin,restore_calls,restore_ms,display_fps,gc_count,outside_update_ms,update_ms,before_drive_ms");
            phaseStart=previous=Stopwatch.GetTimestamp();
            Debug.Log("FRAME_TEST_READY");
        }

#if UNITY_STANDALONE_WIN
        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        struct MemoryInfo
        {
            internal uint Size,Faults;
            internal UIntPtr Peak,Working,PagedPeak,Paged,UnpagedPeak,Unpaged,Swap,PeakSwap;
        }
        [System.Runtime.InteropServices.DllImport("kernel32.dll")] static extern IntPtr GetCurrentProcess();
        [System.Runtime.InteropServices.DllImport("psapi.dll")] static extern bool GetProcessMemoryInfo(IntPtr process,ref MemoryInfo info,uint size);
#endif
        static long WorkingSet()
        {
#if UNITY_STANDALONE_WIN
            var info=new MemoryInfo { Size=(uint)System.Runtime.InteropServices.Marshal.SizeOf<MemoryInfo>() };
            return GetProcessMemoryInfo(GetCurrentProcess(),ref info,info.Size) ? (long)info.Working.ToUInt64() : -1;
#else
            using var process=Process.GetCurrentProcess();
            return process.WorkingSet64>0 ? process.WorkingSet64 : -1;
#endif
        }

        public static void StartWait() => waitStart=Stopwatch.GetTimestamp();
        public static void EndWait() => waiting+=Stopwatch.GetTimestamp()-waitStart;

        // Measure a real editor command, the next update showing the level,
        // and a paused step that consumes it. No simulated pointer latency.
        static void ProbeOpening(Project project)
        {
            var pin=project.ViewedChip.GetInputPins()[0];
            if(accepted==0)
            {
                if(!project.IsOpening || !project.CanEditViewedChip)
                    throw new InvalidOperationException("Missed opening input window");
                uint before=pin.Pin.PlayerInputState;
                pin.ToggleState(0);
                requested=pin.Pin.PlayerInputState;
                if(requested==before) throw new InvalidOperationException("Input not accepted");
                accepted=Stopwatch.GetTimestamp();
                return;
            }
            if(echoed==0 && pin.Pin.State==requested) echoed=stamp;
            if(project.IsOpening) return;
            if(prepared==0)
            {
                prepared=stamp;
                stepTick=project.CompletedTick+1;
                project.advanceSingleSimStep=true;
                return;
            }
            if(project.CompletedTick<stepTick || project.ViewedChip.PublishedTick<stepTick) return;
            if(project.CompletedTick!=stepTick || echoed==0 ||
               project.rootSimChip.GetSimPinFromAddress(pin.Pin.Address).State!=requested)
                throw new InvalidOperationException("First step lost input or ran twice");
            double ms=1000d/Stopwatch.Frequency;
            File.WriteAllText(Path.Combine(Folder,reopen==0?"opening.csv":"reopen.csv"),
                "load_project_ms,first_update_ms,ready_ms,frames_while_loading,compile_ms,bind_ms,plan_ms,discarded,binary_hits,reused_graphs,accepted_ms,echo_ms,step_published_ms,step_tick,sim_chips,sim_pins,graph_hits,graph_builds,generated_ops,restored_blocks,instance_bindings,route_bindings,cache_read_bytes,managed_bytes,working_set_bytes,first_publication_ms\n"+
                $"{(loaded-openStart)*ms:F3},{(firstFrame-openStart)*ms:F3},{(prepared-openStart)*ms:F3},{loadingFrames},{project.CompileMs:F3},{project.BindMs:F3},{project.PlanMs:F3},{project.DiscardedPlans},{ProgramImage.Hits},{project.ReusedGraphs},{(accepted-openStart)*ms:F3},{(echoed-accepted)*ms:F3},{(stamp-prepared)*ms:F3},{stepTick},{SimChip.Instances-chips},{SimChip.CreatedPins-pinCount},{ProgramImage.GraphHits},{ProgramImage.GraphBuilds},{LogicBlock.Generated},{LogicBlock.Restored},"+
                $"{DefinitionCompiler.InstanceBindings-bindings},{DefinitionCompiler.RouteBindings-routes},{ProgramImage.ReadBytes-readBytes},{GC.GetTotalMemory(false)},{WorkingSet()},{(stamp-openStart)*ms:F3}\n");
            readBytes=ProgramImage.ReadBytes;
            bindings=DefinitionCompiler.InstanceBindings;
            routes=DefinitionCompiler.RouteBindings;
            chips=SimChip.Instances;
            pinCount=SimChip.CreatedPins;
            if(reopen!=0) { openingDone=true; return; }
            reopen++;
            loadingFrames=0;
            firstFrame=accepted=echoed=prepared=0;
            openStart=Stopwatch.GetTimestamp();
            project.LoadDevChipOrCreateNewIfDoesntExist(project.ActiveDevChipName);
            loaded=Stopwatch.GetTimestamp();
        }

        // Called inside the same command boundary as ordinary UI actions.
        public static void Drive(Project project)
        {
            if(finished) return;
            stamp=Stopwatch.GetTimestamp();
            if(firstFrame==0) firstFrame=stamp;
            if(project.IsOpening) loadingFrames++;
            if(OpeningOnly)
            {
                try
                {
                    if(stamp-openStart>60L*Stopwatch.Frequency) throw new TimeoutException("Opening command");
                    ProbeOpening(project);
                }
                catch(Exception error)
                {
                    finished=true;
                    csv.Dispose();
                    Debug.LogException(error);
                    Application.Quit(1);
                    return;
                }
            }
            else if(!project.IsOpening && !ready)
            {
                ready=true;
                planReady=stamp;
                if(Array.IndexOf(Args,"-showPrefs")>=0)
                    Graphics.UIDrawer.SetActiveMenu(Graphics.UIDrawer.MenuType.Preferences);
                double ms=1000d/Stopwatch.Frequency;
                File.WriteAllText(Path.Combine(Folder,reopen==0?"opening.csv":"reopen.csv"),
                    "load_project_ms,first_update_ms,ready_ms,frames_while_loading,compile_ms,bind_ms,plan_ms,discarded,binary_hits,reused_graphs\n"+
                    $"{(loaded-openStart)*ms:F3},{(firstFrame-openStart)*ms:F3},{(stamp-openStart)*ms:F3},{loadingFrames},{project.CompileMs:F3},{project.BindMs:F3},{project.PlanMs:F3},{project.DiscardedPlans},{ProgramImage.Hits},{project.ReusedGraphs}\n");
            }
            tick=project.CompletedTick;
            published=project.ViewedChip.PublishedTick;
            var inputs=project.ViewedChip.GetInputPins();
            firstPin=inputs.Length==0 ? 0 : inputs[0].Pin.State;
            if(published>tick) throw new InvalidOperationException("Partial publication");
            while(visible<latched && commands[visible].FirstTick<=published)
            {
                if(commands[visible].FirstTick!=0) commands[visible].Visible=stamp;
                visible++;
            }
            int next=(int)((stamp-phaseStart)*inputRate/Stopwatch.Frequency);
            if(phase>0 && next!=inputIndex)
            {
                var pins=project.ViewedChip.GetInputPins();
                if(pins.Length>0) pins[0].Pin.PlayerInputState^=1;
                if(commands!=null && pins.Length>0)
                    commands[sent++]=new Command { Sent=Stopwatch.GetTimestamp(), Value=pins[0].Pin.PlayerInputState };
                inputIndex=next;
            }
            if(!PhaseComplete) return;
            project.description.Prefs_SimPaused=phase==3;
            project.description.Pace=phase==2 || unlimitedTrial ? SimulationPace.Unlimited : SimulationPace.RealTime;
            project.description.Prefs_SimTargetStepsPerSecond=phase==0 ? 1000 : 20000;
        }

        static bool PhaseComplete => !OpeningOnly && (!waitForPlan || ready) &&
            stamp-(waitForPlan && phase==0 ? planReady : phaseStart)>=Duration*Stopwatch.Frequency;

        public static void Record()
        {
            if(finished) return;
            double elapsed=(stamp-phaseStart)/(double)Stopwatch.Frequency;
            double ms=1000d/Stopwatch.Frequency;
            long end=Stopwatch.GetTimestamp();
            var sample=new Sample
            {
                Outside=previousEnd==0?0:(updateStart-previousEnd)*ms,
                Update=(end-updateStart)*ms, ToDrive=(stamp-updateStart)*ms,
                Phase=phase, Seconds=elapsed, Frame=Time.frameCount, Rendered=Time.renderedFrameCount,
                Tick=tick, Interval=(stamp-previous)*ms, Wait=waiting*ms, Input=inputIndex,
                Published=published, Pin=firstPin, Restores=restores, Restore=restoreTime*ms,
                Fps=Graphics.PreferencesMenu.FramesPerSecond, Collections=GC.CollectionCount(0)
            };
            if(samples==null) sample.Write();
            else samples[recorded++]=sample;
            previous=stamp;
            previousEnd=end;
            waiting=0;
            if(OpeningOnly && openingDone)
            {
                finished=true;
                csv.Dispose();
                Main.ActiveProject.NotifyExit();
                Debug.Log("OPENING_TEST_OK");
                Application.Quit();
                return;
            }
            if(!PhaseComplete) return;
            csv.Flush();
            Debug.Log($"FRAME_TEST {Names[phase]} {Screen.width}x{Screen.height} frame={Time.frameCount} tick={tick}");
            phaseStart=stamp;
            inputIndex=0;
            if(unlimitedTrial && phase==0) { phase=3; return; }
            if(++phase<Names.Length) return;
            finished=true;
            if(samples!=null)
            {
                for(int i=0;i<recorded;i++) samples[i].Write();
                WriteLatency();
            }
            csv.Dispose();
            Main.ActiveProject.NotifyExit();
            Debug.Log("FRAME_TEST_OK");
            Application.Quit();
        }
    }
}
#endif
