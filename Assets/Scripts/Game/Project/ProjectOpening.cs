using System;
using System.Diagnostics;
using System.Threading;
using DLS.Description;
using DLS.SaveSystem;
using DLS.Simulation;

namespace DLS.Game
{
    public partial class Project
    {
        sealed class Opening
        {
            internal long Edits, LibraryVersion;
            internal PropagationModel Model;
            internal bool Pack, Failed;
            internal ChipLibrary Library;
            internal ChipDescription Root;
            internal SimulationRandom Random;
            internal bool Current(Project p) => p.opening==this && p.editModeChip.EditVersion==Edits &&
                p.chipLibrary.Version==LibraryVersion && p.description.Propagation==Model &&
                p.description.ExperimentalPack64==Pack;
        }

        volatile Opening opening;
        // Keep at most one isolated dependency graph. Its compiler caches
        // definitions and recipes, never SimChip instances, clocks or RAM.
        ChipLibrary preparedLibrary;
        long preparedVersion=-1;
        bool preparedPack;
        PropagationModel preparedModel;
        long queuedRequests;
        internal bool IsOpening => editModeChip!=null && editModeChip.SimChip==null;
        internal string OpeningMessage => opening?.Failed==true ?
            "Could not prepare simulation. Edit the circuit or restart to retry." :
            "Preparing simulation... You can keep editing.";
#if SIM_TEST || UNITY_EDITOR
        internal int DiscardedPlans;
        internal int ReusedGraphs;
        internal double CompileMs, BindMs, PlanMs;
        internal Action OpeningBarrier;
#endif
        // Main thread only. Input levels are sampled separately, immediately
        // before the first tick. Repeated edits coalesce into the newest request.
        internal void RefreshOpening()
        {
            if(!IsOpening || opening?.Current(this)==true) return;
            var root=editModeChip.EditVersion==0 ? editModeChip.LastSavedDescription :
                DescriptionCreator.CreateChipDescription(editModeChip);
            var copy=preparedLibrary;
            if(editModeChip.EditVersion!=0 || preparedVersion!=chipLibrary.Version ||
               preparedPack!=description.ExperimentalPack64 || preparedModel!=description.Propagation ||
               copy==null || !copy.HasChip(root.Name) || !chipLibrary.TryGetChipDescription(root.Name,out var saved) ||
               saved!=root)
            {
                copy=chipLibrary.Snapshot(root);
                copy.Compiler.UseImages=true;
            }
            opening=new Opening
            {
                Edits=editModeChip.EditVersion, LibraryVersion=chipLibrary.Version,
                Model=description.Propagation, Pack=description.ExperimentalPack64,
                Library=copy, Root=copy.GetChipDescription(root.Name), Random=Simulator.rng.Fork()
            };
        }

        // Single simulation worker. Only isolated data is touched without the
        // frame lock. A cancelled request never advances the live random stream.
        void BuildOpening(Opening request)
        {
            // Only the request identity is safe to inspect outside Boundary.
            // Never capture the editable chip in a compiler or a cached plan.
            void CheckCurrent()
            {
                if(opening!=request) throw new OperationCanceledException();
            }
            EventPlan candidate=null;
            SimChip root=null;
            Exception failure=null;
            int depth=0;
            Simulator.Model=request.Model;
            Simulator.Pack=request.Pack;
            Monitor.Exit(Boundary);
            try
            {
#if SIM_TEST || UNITY_EDITOR
                OpeningBarrier?.Invoke();
                var watch=Stopwatch.StartNew();
#endif
                CheckCurrent();
                var definition=request.Library.Compiler.Compile(request.Root,request.Edits==0,CheckCurrent);
                CheckCurrent();
#if SIM_TEST || UNITY_EDITOR
                CompileMs=watch.Elapsed.TotalMilliseconds;
                watch.Restart();
#endif
                root=request.Edits==0 ? DefinitionCompiler.OpenRoot(definition,request.Random,CheckCurrent) :
                    DefinitionCompiler.Instantiate(definition,-1,null,null,request.Random,
                        request.Model==PropagationModel.SimpleDLS && Simulator.UseTables,CheckCurrent);
                if(request.Edits!=0) root.Template=null;
                root.IndexView();
                if(request.Model==PropagationModel.SimpleDLS) depth=Simulator.Depth(root);
                CheckCurrent();
#if SIM_TEST || UNITY_EDITOR
                BindMs=watch.Elapsed.TotalMilliseconds;
                watch.Restart();
#endif
                candidate=new EventPlan(root,request.Model==PropagationModel.Snapshot,CheckCurrent);
#if SIM_TEST || UNITY_EDITOR
                PlanMs=watch.Elapsed.TotalMilliseconds;
#endif
            }
            catch(Exception ex) { failure=ex; }
            finally { Monitor.Enter(Boundary); }

            if(!simThreadActive || !request.Current(this))
            {
                candidate?.Dispose();
#if SIM_TEST || UNITY_EDITOR
                DiscardedPlans++;
#endif
                return;
            }
            if(failure!=null)
            {
                request.Failed=true;
                throw failure;
            }
            Simulator.Prepare(root,candidate,depth);
            if(request.Edits==0)
            {
#if SIM_TEST || UNITY_EDITOR
                if(request.Library==preparedLibrary) ReusedGraphs++;
#endif
                preparedLibrary=request.Library;
                preparedVersion=request.LibraryVersion;
                preparedPack=request.Pack;
                preparedModel=request.Model;
            }
            Simulator.rng=request.Random;
            Simulator.Revision++;
            editModeChip.SetSimChip(root);
            opening=null;
            var views=chipViewStack.ToArray();
            for(int i=views.Length-2;i>=0;i--)
            {
                var match=root.TryGetSubChipFromID(views[i].ViewOwner);
                if(!match.success)
                {
                    while(chipViewStack.Count>views.Length-i-1) chipViewStack.Pop();
                    UpdateViewedChipsString();
                    break;
                }
                root=match.chip;
                views[i].SetSimChip(root);
            }
            inputPins=editModeChip.GetInputPins();
            budget.Suspend();
            PublishView();
        }
    }
}
