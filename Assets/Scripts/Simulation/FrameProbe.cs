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
        static int Duration => phase==0 ? 4 : phase==2 ? realTimeSeconds : 10;
        internal static bool Enabled => Index>=0;
        static string Folder => Path.GetFullPath(Args[Index+1]);
        internal static string DataPath => Path.Combine(Folder,"scratch");
        static readonly string[] Names={"Paused","RealTime1000","RealTime20000","Unlimited"};
        static StreamWriter csv;
        static long waitStart,waiting,previous,phaseStart,stamp,tick;
        static int phase,inputIndex;
        static long published;
        static uint firstPin;
        static bool finished,ready;
        static readonly bool OpeningOnly=Array.IndexOf(Args,"-openingOnly")>=0;
        static int reopen;
        static long openStart,loaded,firstFrame;
        static int loadingFrames;

        public static void Open(AudioState audio)
        {
            CultureInfo.CurrentCulture=CultureInfo.InvariantCulture;
            int duration=Array.IndexOf(Args,"-frameRealTimeSeconds");
            if(duration>=0) realTimeSeconds=Math.Max(10,int.Parse(Args[duration+1]));
            Application.runInBackground=true;
            Application.targetFrameRate=120;
            string source=Args[Index+2];
            const string name="32-bit Computer";
            const string chip="32-bit ALU&Reg";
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
            csv.WriteLine("phase,elapsed_s,frame,rendered,tick,interval_ms,lock_wait_ms,input,published,first_pin");
            phaseStart=previous=Stopwatch.GetTimestamp();
            Debug.Log("FRAME_TEST_READY");
        }

        public static void StartWait() => waitStart=Stopwatch.GetTimestamp();
        public static void EndWait() => waiting+=Stopwatch.GetTimestamp()-waitStart;

        // Called inside the same command boundary as ordinary UI actions.
        public static void Drive(Project project)
        {
            if(finished) return;
            stamp=Stopwatch.GetTimestamp();
            if(firstFrame==0) firstFrame=stamp;
            if(project.IsOpening) loadingFrames++;
            else if(!ready)
            {
                ready=true;
                double ms=1000d/Stopwatch.Frequency;
                File.WriteAllText(Path.Combine(Folder,reopen==0?"opening.csv":"reopen.csv"),
                    "load_project_ms,first_update_ms,ready_ms,frames_while_loading,compile_ms,bind_ms,plan_ms,discarded,binary_hits,reused_graphs\n"+
                    $"{(loaded-openStart)*ms:F3},{(firstFrame-openStart)*ms:F3},{(stamp-openStart)*ms:F3},{loadingFrames},{project.CompileMs:F3},{project.BindMs:F3},{project.PlanMs:F3},{project.DiscardedPlans},{ProgramImage.Hits},{project.ReusedGraphs}\n");
                if(OpeningOnly && reopen==0)
                {
                    reopen++;
                    ready=false;
                    loadingFrames=0;
                    firstFrame=0;
                    openStart=Stopwatch.GetTimestamp();
                    project.LoadDevChipOrCreateNewIfDoesntExist(project.ActiveDevChipName);
                    loaded=Stopwatch.GetTimestamp();
                }
            }
            tick=project.CompletedTick;
            published=project.ViewedChip.PublishedTick;
            var inputs=project.ViewedChip.GetInputPins();
            firstPin=inputs.Length==0 ? 0 : inputs[0].Pin.State;
            if(published>tick) throw new InvalidOperationException("Partial publication");
            int next=(int)((stamp-phaseStart)*8/Stopwatch.Frequency);
            if(phase>0 && next!=inputIndex)
            {
                var pins=project.ViewedChip.GetInputPins();
                if(pins.Length>0) pins[0].Pin.PlayerInputState^=1;
                inputIndex=next;
            }
            if(OpeningOnly || stamp-phaseStart<Duration*Stopwatch.Frequency) return;
            project.description.Prefs_SimPaused=phase==3;
            project.description.Pace=phase==2 ? SimulationPace.Unlimited : SimulationPace.RealTime;
            project.description.Prefs_SimTargetStepsPerSecond=phase==0 ? 1000 : 20000;
        }

        public static void Record()
        {
            if(finished) return;
            double elapsed=(stamp-phaseStart)/(double)Stopwatch.Frequency;
            double ms=1000d/Stopwatch.Frequency;
            csv.WriteLine($"{Names[phase]},{elapsed:F6},{Time.frameCount},{Time.renderedFrameCount},{tick},{(stamp-previous)*ms:F4},{waiting*ms:F4},{inputIndex},{published},{firstPin}");
            previous=stamp;
            waiting=0;
            if(OpeningOnly && ready)
            {
                finished=true;
                csv.Dispose();
                Main.ActiveProject.NotifyExit();
                Debug.Log("OPENING_TEST_OK");
                Application.Quit();
                return;
            }
            if(OpeningOnly || elapsed<Duration) return;
            csv.Flush();
            Debug.Log($"FRAME_TEST {Names[phase]} {Screen.width}x{Screen.height} frame={Time.frameCount} tick={tick}");
            phaseStart=stamp;
            inputIndex=0;
            if(++phase<Names.Length) return;
            finished=true;
            csv.Dispose();
            Main.ActiveProject.NotifyExit();
            Debug.Log("FRAME_TEST_OK");
            Application.Quit();
        }
    }
}
#endif
