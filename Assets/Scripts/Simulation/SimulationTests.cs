#if SIM_TEST || UNITY_EDITOR
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Globalization;
using DLS.Game;
using DLS.Description;
using DLS.SaveSystem;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace DLS.Simulation
{
    public static partial class SimulationTests
    {
        static readonly string[] Cases = { "XOR", "ADDER-8", "ALU-8", "REG-8", "D-LATCH", "FLIP-FLOP", "TOGGLE", "MEM-256", "RAM-sync", "WIP2" };
        static readonly DevPinInstance[] Empty = Array.Empty<DevPinInstance>();
        static ChipLibrary library;
        static string folder;
        static bool allocationCounter;

        // Some Mono versions expose a stub counter. Report it as unavailable
        // and use the separate Development Player GC.Alloc pass for acceptance.
        static long AllocatedSince(long start) => allocationCounter ? GC.GetAllocatedBytesForCurrentThread()-start : -1;

#if SIM_TEST
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        static void Player()
        {
            if (FrameProbe.Enabled) return;
            try { Run(); Application.Quit(0); }
            catch (Exception e) { Debug.LogException(e); Application.Quit(1); }
        }
#endif
        public static void Run()
        {
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            var args = Environment.GetCommandLineArgs();
            LogicSchedule.Reorder=!args.Contains("-originalOrder");
            int width=Array.IndexOf(args,"-denseWidth");
            DLS.Kernel.NativeLogic.DenseWidth=width<0?16:int.Parse(args[width+1]);
            width=Array.IndexOf(args,"-packWidth");
            LogicSchedule.PackWidth=width<0?64:int.Parse(args[width+1]);
            EventPlan.Advance=!args.Contains("-serialPcg");
            EventPlan.Quiet=!args.Contains("-noQuiet");
            EventPlan.InputEvents=!args.Contains("-noInputs");
            EventPlan.EventBuses=!args.Contains("-noBuses");
            int index = Array.IndexOf(args, "-simTests");
            folder = index < 0 ? "Tests/Editor" : args[index+1];
            Directory.CreateDirectory(folder);
            int chipsIndex = Array.IndexOf(args,"-chips");
            string chips=chipsIndex<0 ? "TestData/Projects/MainTest/Chips" : args[chipsIndex+1];
            string[] paths = Directory.GetFiles(chips, "*.json").OrderBy(p=>p,StringComparer.Ordinal).ToArray();
            var custom = paths.Select(p=>Serializer.DeserializeChipDescription(File.ReadAllText(p))).ToArray();
            var builtin = BuiltinChipCreator.CreateAllBuiltinChipDescriptions();
            UpgradeHelper.ApplyVersionChanges(custom, builtin);
            library = new ChipLibrary(custom, builtin);
            int orderIndex=Array.IndexOf(args,"-orderProbe");
            File.WriteAllText(folder+"/machine.txt", $"{Application.unityVersion} {Application.platform} {SystemInfo.processorType} {SystemInfo.operatingSystem} Stopwatch={Stopwatch.Frequency} seed=1 clock={(orderIndex>=0 ? 250 : 4)}\n");
            using (var sha = System.Security.Cryptography.SHA256.Create())
                File.WriteAllLines(folder+"/inputs.sha256", paths.Select(p=>BitConverter.ToString(sha.ComputeHash(File.ReadAllBytes(p))).Replace("-","").ToLowerInvariant()+" "+Path.GetFileName(p)));
            library.CacheDirectory=folder+"/cache";
            library.InvalidatePlans();
            long prior=GC.GetAllocatedBytesForCurrentThread();
            var probe=new byte[16384];
            allocationCounter=GC.GetAllocatedBytesForCurrentThread()-prior>=probe.Length;
            GC.KeepAlive(probe);
            if(args.Contains("-quiet14"))
            {
                CheckActivity14();
                Debug.Log("SIM_TEST_OK");
                return;
            }
            int coldOrder=Array.IndexOf(args,"-coldOrder145");
            if(coldOrder>=0)
            {
                VerifyColdOrder145(int.Parse(args[coldOrder+1]));
                Debug.Log("SIM_TEST_OK");
                return;
            }
            if(args.Contains("-verifyDrivers145"))
            {
                VerifyLocalDrivers145();
                Debug.Log("SIM_TEST_OK");
                return;
            }
            if(args.Contains("-sharedOpen145"))
            {
                SharedOpening();
                Debug.Log("SIM_TEST_OK");
                return;
            }
            if(args.Contains("-verifyShared145"))
            {
                VerifyShared145();
                Debug.Log("SIM_TEST_OK");
                return;
            }
            if(args.Contains("-sharedBench145"))
            {
                SharedBench145(args);
                Debug.Log("SIM_TEST_OK");
                return;
            }
            if(args.Contains("-driverBench145"))
            {
                DriverBench145(args.Contains("-profileDrivers"));
                Debug.Log("SIM_TEST_OK");
                return;
            }
            if(args.Contains("-heldBank145"))
            {
                HeldBank145();
                Debug.Log("SIM_TEST_OK");
                return;
            }
            if(args.Contains("-verifyHeld145"))
            {
                VerifyHeld145();
                Debug.Log("SIM_TEST_OK");
                return;
            }
            if(args.Contains("-verifyRoutes145"))
            {
                VerifyRoutes145();
                Debug.Log("SIM_TEST_OK");
                return;
            }
            if(args.Contains("-verifyActive145"))
            {
                VerifyFeedback145();
                VerifyActive145();
                Debug.Log("SIM_TEST_OK");
                return;
            }
            if(args.Contains("-verifyBatch145"))
            {
                VerifyBatchRecovery145();
                Debug.Log("SIM_TEST_OK");
                return;
            }
            if(args.Contains("-batchProbe145") || args.Contains("-batchBench145"))
            {
                BatchBench145(args.Contains("-batchProbe145"));
                Debug.Log("SIM_TEST_OK");
                return;
            }
            if(args.Contains("-verifyPorts145"))
            {
                VerifyPorts145();
                Debug.Log("SIM_TEST_OK");
                return;
            }
            int storage=Array.IndexOf(args,"-orderedStorage145");
            int ports=Array.IndexOf(args,"-portBench145");
            if(storage>=0 || ports>=0)
            {
                int size=int.Parse(args[(storage>=0 ? storage : ports)+1]);
                if(size<1) throw new ArgumentOutOfRangeException(nameof(size));
                if(storage>=0) VerifyOrderedStorage145(size);
                else PortBench145(size);
                Debug.Log("SIM_TEST_OK");
                return;
            }
            if(args.Contains("-verifyEdits145"))
            {
                VerifyEditGroups145();
                Debug.Log("SIM_TEST_OK");
                return;
            }
            if(args.Contains("-verify145"))
            {
                Verify145();
                Debug.Log("SIM_TEST_OK");
                return;
            }
            if(args.Contains("-verify14"))
            {
                Verify14();
                Debug.Log("SIM_TEST_OK");
                return;
            }
            int costIndex=Array.IndexOf(args,"-divCost");
            if(costIndex>=0)
            {
                LogicBlock.Adaptive=!args.Contains("-noAdaptive");
                DivCost(args[costIndex+1],!args.Contains("-noEvents"));
                Debug.Log("SIM_TEST_OK");
                return;
            }
            if(orderIndex>=0)
            {
                OrderProbe(args[orderIndex+1]);
                Debug.Log("SIM_TEST_OK");
                return;
            }
            if(args.Contains("-alloc"))
            {
                AllocationChecks();
                Debug.Log("SIM_TEST_OK");
                return;
            }
            int replayIndex=Array.IndexOf(args,"-replay");
            if(replayIndex>=0)
            {
                using var output=new StreamWriter(folder+"/replayed.csv");
                output.WriteLine("tick,hash,pcg,notes");
                ReplayReader.Play(args[replayIndex+1],library,(tick,c)=>
                {
                    Simulator.RestoreViews();
                    output.WriteLine($"{tick},{Digest(c,14695981039346656037UL):x16},{Simulator.Pcg},{Simulator.NoteHash:x16}");
                });
                Simulator.Reset();
                Debug.Log("SIM_TEST_OK");
                return;
            }
            var granularity=new long[65536];
            for(int i=0;i<granularity.Length;i++)
            {
                long begin=Stopwatch.GetTimestamp();
                granularity[i]=Stopwatch.GetTimestamp()-begin;
            }
            Array.Sort(granularity);
            File.WriteAllText(folder+"/instrumentation.txt",$"allocationCounter={allocationCounter} Stopwatch ticks between adjacent reads mean={granularity.Average():F4} p50={granularity[32767]} p95={granularity[62259]} p99={granularity[64880]}");
            if(args.Contains("-variants13"))
            {
                Performance13();
                Debug.Log("SIM_TEST_OK");
                return;
            }
            if(args.Contains("-pair13"))
            {
                Simulator.Pack=Simulator.Native=Simulator.UseTables=true;
                Simulator.ShareSignals=!args.Contains("-noShare");
                Simulator.FastConflicts=!args.Contains("-noConflicts");
                DLS.Kernel.NativeLogic.Events=!args.Contains("-noEvents");
                EventPlan.MixedEnabled=!args.Contains("-noMixed");
                if(args.Contains("-noNative")) Simulator.Native=false;
                Simulator.Model=PropagationModel.SimpleDLS;
                library.InvalidatePlans();
                Measure("07",1);
                Simulator.Model=PropagationModel.Snapshot;
                Measure("07-snapshot",1);
                Simulator.Reset();
                Debug.Log("SIM_TEST_OK");
                return;
            }
            CacheChecks();
            Checks();
            LogicChecks();
            LocalOrderChecks();
            ReplayChecks();
            ThreadChecks();
            OpeningChecks();
            Version13Checks();
            StressChecks();
            if(args.Contains("-synthetic")) Synthetic();
            if(!args.Contains("-checksOnly"))
            {
                foreach(string stage in args.Contains("-allStages") ? new[]{"03","04","05","06","07"} : new[]{"07"})
                {
                    Simulator.Native=stage is "06" or "07";
                    Simulator.Pack=stage=="07";
                    Simulator.UseTables=stage!="03";
                    Simulator.ForceFull=stage is "03" or "04";
                    Simulator.Model=PropagationModel.SimpleDLS;
                    library.InvalidatePlans();
                    Measure(stage);
                    Simulator.Model=PropagationModel.Snapshot;
                    Measure(stage+"-snapshot");
                }
            }
            if(args.Contains("-realTime")) RealTimeTrial();
            if(args.Contains("-audit")) AuditChecks();
            Simulator.Reset();
            Check(DLS.Kernel.NativeLogic.Live==0 && DLS.Kernel.Tree64.Live==0 && DLS.Kernel.Calendar.Live==0,"native resources still live");
            File.WriteAllText(folder+"/burst.txt",$"Burst={LogicBlock.RanBurst} Live={DLS.Kernel.NativeLogic.Live} Trees={DLS.Kernel.Tree64.Live} Calendars={DLS.Kernel.Calendar.Live}");
            Debug.Log("SIM_TEST_OK");
        }

        static ulong Digest(SimChip c, ulong h)
        {
            foreach (SimPin p in c.InputPins) h = PinHash(h,p);
            foreach (SimPin p in c.OutputPins) h = PinHash(h,p);
            foreach (uint x in c.InternalState) h = (h ^ x)*1099511628211UL;
            foreach (var child in c.SubChips) h = Digest(child,(h ^ (uint)child.ID)*1099511628211UL);
            return h;
        }

        static ulong PinHash(ulong h, SimPin p) =>
            (((h ^ p.State)*1099511628211UL ^ (uint)p.latestSourceID)*1099511628211UL ^ (uint)p.latestSourceParentChipID)*1099511628211UL;

        static void Measure(string stage,int repeats=7)
        {
            using var csv = new StreamWriter(folder+"/"+stage+".csv") { AutoFlush = true };
            using var trace = new StreamWriter(folder+"/"+stage+".trace") { AutoFlush = true };
            csv.WriteLine("chip,run,ticks,build_ms,p50_us,p95_us,p99_us,tps,gc_bytes,ranks,executed,full_chunks,partial_chunks,links");
            foreach (string name in Cases)
            {
                Debug.Log("Measuring "+stage+" "+name);
                var desc = library.GetChipDescription(name);
                var audio = new SimAudio();
                int n = name is "MEM-256" or "RAM-sync" or "WIP2" ? 128 : 2048;
                var times = new long[n];
                for (int run=0; run<repeats; run++)
                {
                    Simulator.Reset();

                    Simulator.stepsPerClockTransition = 4;
                    var sw = Stopwatch.StartNew();
                    var root = Simulator.BuildSimChip(desc,library);
                    Simulator.Prepare(root);
                    double build = sw.Elapsed.TotalMilliseconds;
                    for (int t=1; t<=205; t++)
                    {
                        Drive(root,desc,t);
                        Simulator.RunSimulationStep(root,Empty,audio);
                        if (run==0) Simulator.RestoreViews();
                        if (run==0) trace.WriteLine($"{name},{t},{Digest(root,14695981039346656037UL):x16}");
                    }
                    var plan=Simulator.Plan;
                    plan.Executed=plan.Full=plan.Partial=plan.Links=0;
                    long bytes = GC.GetAllocatedBytesForCurrentThread();
                    long start = Stopwatch.GetTimestamp();
                    for (int i=0; i<n; i++)
                    {
                        Drive(root,desc,i+206);
                        long a = Stopwatch.GetTimestamp();
                        Simulator.RunSimulationStep(root,Empty,audio);
                        times[i] = Stopwatch.GetTimestamp()-a;
                    }
                    double tps = (double)n*Stopwatch.Frequency/(Stopwatch.GetTimestamp()-start);
                    bytes = AllocatedSince(bytes);
                    Array.Sort(times);
                    double P(int k) => times[(n*k-1)/100]*1e6/Stopwatch.Frequency;
                    csv.WriteLine($"{name},{run},{n},{build:F4},{P(50):F3},{P(95):F3},{P(99):F3},{tps:F1},{bytes},{plan.Count},{plan.Executed},{plan.Full},{plan.Partial},{plan.Links}");
                }
            }
        }

        static void Drive(SimChip root, ChipDescription d, int tick)
        {
            uint x = (uint)(tick/10)*2654435761u;
            for (int i=0;i<root.InputPins.Length;i++)
            {
                root.InputPins[i].State = x & ((1u<<(int)d.InputPins[i].BitCount)-1);
                x = x*1664525u+1013904223u;
            }
        }
    }
}
#endif
