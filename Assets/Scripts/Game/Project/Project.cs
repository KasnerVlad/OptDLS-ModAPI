using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using DLS.Description;
using DLS.Graphics;
using DLS.SaveSystem;
using DLS.Simulation;
using Seb.Helpers;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace DLS.Game
{
	public partial class Project
	{
		public enum SaveMode
		{
			Normal,
			Rename,
			SaveAs
		}

		public static Project ActiveProject;
		public readonly ChipLibrary chipLibrary;

		public ChipInteractionController controller;
		public ProjectDescription description;

		// ---- Display state ----
		public bool ShowGrid => description.Prefs_GridDisplayMode == 1;
		public bool PinNameDisplayIsTabToggledOn;

		// ---- Chip view / edit state ----
		// At the bottom of the stack is the chip that currently is being edited. 
		// If chips are entered in view mode, they will be placed above on the stack.
		public readonly Stack<DevChipInstance> chipViewStack = new();

		SimChip ViewedSimChip => ViewedChip.SimChip;

		// The chip currently in view. This chip may be in view-only mode.
		public DevChipInstance ViewedChip => chipViewStack.Peek();
		public bool CanEditViewedChip => chipViewStack.Count == 1;
		public string ActiveDevChipName => ViewedChip.ChipName;

		public bool ChipHasBeenSavedBefore => ViewedChip.LastSavedDescription != null;

		// String representation of the viewed chips stack for display purposes
		public string viewedChipsString = string.Empty;

		// The chip currently being edited. (This is not necessarily the currently viewed chip)
		DevChipInstance editModeChip;
		public AudioState audioState;

		// ---- Simulation settings and state ----
		// Mono's Monitor is not FIFO. Announce the UI request before entering
		// so a continuously busy worker cannot repeatedly reacquire the gate.
		internal readonly object Boundary = new();
		int waitingForFrame;
		int synchronousRequests;
		bool runningBatch;
		bool publicationRequested;
		static readonly bool BackgroundEdits = Array.IndexOf(Environment.GetCommandLineArgs(),"-syncEdits")<0;
#if SIM_TEST || UNITY_EDITOR
		internal Action EditBarrier;
		internal int MergedEditBatches;
#endif
		ulong pendingKeys;
		public long CompletedTick { get; private set; }

		// Called with Boundary held. Only actions that inspect or replace the
		// live graph need to wait. Ordinary drawing uses the presentation copy.
		void Synchronize()
		{
			if (!runningBatch) return;
			Interlocked.Increment(ref synchronousRequests);
			try
			{
				while (runningBatch) Monitor.Wait(Boundary);
			}
			finally { Interlocked.Decrement(ref synchronousRequests); }
		}

		internal readonly struct FrameAccess : IDisposable
		{
			readonly object gate;
			readonly Project project;

			internal FrameAccess(Project owner)
			{
				project=owner;
				gate = owner.Boundary;
				Interlocked.Increment(ref owner.waitingForFrame);
				try { Monitor.Enter(gate); }
				finally { Interlocked.Decrement(ref owner.waitingForFrame); }
			}

			public void Dispose()
			{
				try { project.inputChanges.Sample(project.inputPins); }
				finally
				{
					Monitor.PulseAll(gate);
					Monitor.Exit(gate);
				}
			}
		}

		internal FrameAccess EnterFrame(bool render = false)
		{
			var access = new FrameAccess(this);
			if (!render) Synchronize();
			return access;
		}
		readonly InputChanges inputChanges=new();
		Thread simThread;
		TickBudget budget = new();
		readonly TickStats stats = new();
		public long PendingSteps => budget.Remaining;
		public double Lag => budget.DroppedSeconds;
		public double TickMicros => stats.Microseconds;
		public string Diagnostic { get; private set; }
		ReplayJournal journal;
		bool recording;
		internal void CaptureCommands()
		{
			if (description.Pace != SimulationPace.Deterministic) { recording = false; return; }
			if (!recording) { journal = new ReplayJournal(); recording = true; }
			journal.Sample(rootSimChip, inputPins, description);
		}

		public void RequestSteps()
		{
			Synchronize();
			if (IsOpening) { budget.Request(description.RequestedSteps); queuedRequests += description.RequestedSteps; return; }
			CaptureCommands();
			journal?.Record("request", description.RequestedSteps);
			budget.Request(description.RequestedSteps);
		}

		public void ExportReplay()
		{
			Synchronize();
			if (IsOpening) return;
			CaptureCommands();
			if (journal == null) return;
			try
			{
				string path = journal.Save(System.IO.Path.Combine(SavePaths.GetProjectPath(description.ProjectName), "Replays"));
				Debug.Log("Saved simulation journal " + path);
			}
			catch (Exception e) { Debug.LogError(e.Message); }
		}
		static readonly bool debug_runSimMainThread = false;
		public const float SimulationPerformanceTimeWindowSec = 1.5f;

		bool simThreadActive;
		public bool advanceSingleSimStep;
		public long simPausedSingleStepCounter;
		DevPinInstance[] inputPins = Array.Empty<DevPinInstance>();
		public int targetTicksPerSecond => Mathf.Max(1, description.Prefs_SimTargetStepsPerSecond);
		public int stepsPerClockTransition => description.Prefs_SimStepsPerClockTick;
		public bool simPaused => description.Prefs_SimPaused;
		public double simAvgTicksPerSec => stats.Tps;
		public SimChip rootSimChip => editModeChip.SimChip;

		public Project(ProjectDescription description, ChipLibrary chipLibrary)
		{
			ActiveProject = this;
			Simulator.Reset(description.DeterministicSeed);
			this.description = description;
			this.chipLibrary = chipLibrary;
			chipLibrary.CacheDirectory = SavePaths.GetProjectPath(description.ProjectName);
			Simulator.Pack = description.ExperimentalPack64;
			chipLibrary.InvalidatePlans();
			SearchPopup.ClearRecentChips();
		}

		public void Update()
		{
			HandleProjectInput();

			if (UIDrawer.ActiveMenu is UIDrawer.MenuType.None or UIDrawer.MenuType.BottomBarMenuPopup)
			{
				controller.Update();
			}

			if (UIDrawer.ActiveMenu == UIDrawer.MenuType.None)
			{
				pendingKeys = SimKeyboardHelper.ReadKeys();
			}

			inputPins = editModeChip.GetInputPins();
			if (IsOpening) RefreshOpening();
			if (runningBatch || IsOpening || BackgroundEdits && simThreadActive && Simulator.PendingEdits)
			{
				publicationRequested = true;
				// Give interactive pins immediate visual feedback even when the
				// output of the current tick is not ready for publication.
				if (CanEditViewedChip)
					foreach (var pin in inputPins) pin.Pin.State = pin.Pin.PlayerInputState;
			}
			else PublishView();
			if (Simulator.CacheWarning != null) { Debug.LogWarning(Simulator.CacheWarning); Simulator.CacheWarning = null; }
			if (Diagnostic != null) { Debug.LogError(Diagnostic); Diagnostic = null; }

			if (debug_runSimMainThread)
			{
				Debug_RunMainThreadSimStep();
			}
		}

		readonly List<SimChip> viewPath = new();
		void PublishView()
		{
			if (IsOpening) return;
			publicationRequested = false;
			Simulator.ApplyModifications();
			// A native child's slot range is bound when its parent is visited.
			foreach (var view in chipViewStack) viewPath.Add(view.SimChip);
			for (int i=viewPath.Count-1;i>=0;i--) Simulator.Plan?.RestoreVisible(viewPath[i]);
			viewPath.Clear();
			ViewedSimChip.IndexView();
			ViewedChip.UpdateStateFromSim(ViewedSimChip, !CanEditViewedChip);
		}

		public void StartSimulation()
		{
			if (debug_runSimMainThread)
			{
				Debug.Log("Simulation will run on main thread");
				return;
			}

			simThreadActive = true;
			inputPins = editModeChip.GetInputPins();
			simThread = new(SimThread)
			{
				Priority = System.Threading.ThreadPriority.Normal,
				Name = "DLS_SimThread",
				IsBackground = true
			};
			simThread.Start();
		}

		public void EnterViewMode(SubChipInstance subchip)
		{
			Synchronize();
			Simulator.ApplyModifications();
			if (chipLibrary.TryGetChipDescription(subchip.Description.Name, out ChipDescription description))
			{
				DevChipInstance viewChip = DevChipInstance.LoadFromDescriptionTest(description, chipLibrary).devChip;
				viewChip.ViewOwner = subchip.ID;
				if (!IsOpening)
				{
					var child = ViewedChip.SimChip.GetSubChipFromID(subchip.ID);
					viewChip.SetSimChip(child);
					Simulator.Plan?.RestoreVisible(child);
					viewChip.UpdateStateFromSim(child, true);
				}

				controller.CancelEverything();
				chipViewStack.Push(viewChip);
				UpdateViewedChipsString();
			}
		}

		public void ReturnToPreviousViewedChip()
		{
			if (chipViewStack.Count > 1)
			{
				chipViewStack.Pop();
				controller.CancelEverything();
				UpdateViewedChipsString();
			}
		}

		public bool AlwaysDrawDevPinNames => AlwaysDrawPinNames(description.Prefs_MainPinNamesDisplayMode);
		public bool AlwaysDrawSubChipPinNames => AlwaysDrawPinNames(description.Prefs_ChipPinNamesDisplayMode);

		bool AlwaysDrawPinNames(int prefIndex) => prefIndex == PreferencesMenu.DisplayMode_Always || (prefIndex == PreferencesMenu.DisplayMode_TabToggle && PinNameDisplayIsTabToggledOn);

		void HandleProjectInput()
		{
			if (UIDrawer.ActiveMenu is UIDrawer.MenuType.None)
			{
				// Step to next simulation frame when paused
				if (simPaused && KeyboardShortcuts.SimNextStepShortcutTriggered)
				{
					advanceSingleSimStep = true;
				}

				if (InputHelper.IsKeyDownThisFrame(KeyCode.Tab))
				{
					PinNameDisplayIsTabToggledOn = !PinNameDisplayIsTabToggledOn;
				}
			}


			PreferencesMenu.HandleKeyboardShortcuts();
		}

		void UpdateViewedChipsString()
		{
			string[] viewedChipNames = chipViewStack.Select(c => c.ChipName).SkipLast(1).Reverse().ToArray();
			viewedChipsString = "Viewing: " + string.Join(" > ", viewedChipNames);
		}


		public void SaveFromDescription(ChipDescription saveChipDescription, SaveMode saveMode = SaveMode.Normal)
		{
			// Do not invalidate definitions while the worker is instantiating them.
			Synchronize();
			// If this chip hasn't been saved before, it can't have been used anyway so no need to update anything
			// (same thing if saving a new version of it)
			if (ViewedChip.LastSavedDescription != null && saveMode != SaveMode.SaveAs)
			{
				UpdateAndSaveAffectedChips(ViewedChip.LastSavedDescription, saveChipDescription, false);
			}

			if (saveMode is SaveMode.Rename)
			{
				string nameOld = ViewedChip.LastSavedDescription.Name;
				Saver.DeleteChip(nameOld, description.ProjectName, false);
				Saver.SaveChip(saveChipDescription, description.ProjectName);
				chipLibrary.NotifyChipRenamed(saveChipDescription, nameOld);
				RenameStarred(saveChipDescription.Name, nameOld, false, false);
				EnsureChipRenamedInCollections(nameOld, saveChipDescription.Name);
				UpdateAndSaveProjectDescription();
			}
			else
			{
				Saver.SaveChip(saveChipDescription, description.ProjectName);

				chipLibrary.NotifyChipSaved(saveChipDescription);
				bool isNewChip = !ChipHasBeenSavedBefore || saveMode is SaveMode.SaveAs;

				// New chips are automatically starred
				if (isNewChip)
				{
					SetStarred(saveChipDescription.Name, true, false, false);
					UpdateAndSaveProjectDescription();
				}
			}

			// Notify the chip itself that it has been saved
			ViewedChip.NotifySaved(saveChipDescription);
			SearchPopup.AddRecentChip(saveChipDescription.Name);
			CameraController.NotifyChipNameChanged(saveChipDescription.Name);
		}

		public bool ActiveChipHasUnsavedChanges()
		{
			// If chip has no last saved description, then has unsaved changes if any elements have been placed inside it
			if (ViewedChip.LastSavedDescription == null)
			{
				return ViewedChip.Elements.Count > 0;
			}

			return Saver.HasUnsavedChanges(ViewedChip.LastSavedDescription, DescriptionCreator.CreateChipDescription(ViewedChip));
		}

		public void CreateBlankDevChip()
		{
			controller = new ChipInteractionController(this);
			DevChipInstance devChip = new();
			devChip.SetSimChip(new SimChip());
			SetNewActiveDevChip(devChip);
		}

		public void LoadDevChipOrCreateNewIfDoesntExist(string chipName)
		{
			Synchronize();
			if (chipLibrary.TryGetChipDescription(chipName, out ChipDescription description))
			{
				controller = new ChipInteractionController(this);

				(DevChipInstance devChip, bool anyElementFailedToLoad) = DevChipInstance.LoadFromDescriptionTest(description, chipLibrary);

				// If any element (subchip, wire) failed to load, then save the updated description right away so that we have the correct version
				if (anyElementFailedToLoad)
				{
					ChipDescription descNew = DescriptionCreator.CreateChipDescription(devChip);
					SetNewActiveDevChip(devChip); // needs to be set before saving
					SaveFromDescription(descNew);
				}

				SetNewActiveDevChip(devChip);
				if (debug_runSimMainThread) devChip.SetSimChip(Simulator.BuildSimChip(devChip.LastSavedDescription,chipLibrary));
				else RefreshOpening();
			}
			else
			{
				CreateBlankDevChip();
			}
		}

		internal void SetNewActiveDevChip(DevChipInstance devChip)
		{
			Synchronize();
			// Pending commands belong to the editor instance. Rebuilding the
			// same instance after a wire edit must keep them.
			if (editModeChip != null && editModeChip != devChip)
			{
				budget = new TickBudget();
				queuedRequests = 0;
				advanceSingleSimStep = false;
				simPausedSingleStepCounter = 0;
				recording = false;
				journal = null;
			}
			opening = null;
			editModeChip = devChip;
			inputPins = devChip.GetInputPins();
			chipViewStack.Clear();
			chipViewStack.Push(devChip);
			viewedChipsString = string.Empty;

			if (devChip.LastSavedDescription != null)
			{
				SearchPopup.AddRecentChip(devChip.LastSavedDescription.Name);
			}
		}

		// Key chip has been bound to a different key, so simulation must be updated
		public void NotifyKeyChipBindingChanged(SubChipInstance keyChip, char newKey)
		{
			Synchronize();
			Simulator.ApplyModifications();
			SimChip simChip = rootSimChip?.GetSubChipFromID(keyChip.ID);
			if (editModeChip.ForwardEdit()) Simulator.Configure(simChip, new uint[] { newKey });
			keyChip.SetKeyChipActivationChar(newKey);
		}

		// Chip's pulse width has been changed, so simulation must be updated
		public void NotifyPulseWidthChanged(SubChipInstance chip, uint widthNew)
		{
			Synchronize();
			Simulator.ApplyModifications();
			SimChip simChip = rootSimChip?.GetSubChipFromID(chip.ID);
			if (editModeChip.ForwardEdit()) Simulator.Configure(simChip, new[] { widthNew });
			chip.InternalData[0] = widthNew;
		}

		// Rom has been edited, so simulation must be updated
		public void NotifyRomContentsEdited(SubChipInstance romChip)
		{
			Synchronize();
			Simulator.ApplyModifications();
			SimChip simChip = rootSimChip?.GetSubChipFromID(romChip.ID);
			if (editModeChip.ForwardEdit()) Simulator.Configure(simChip, (uint[])romChip.InternalData.Clone());
		}

		public void NotifyLEDColourChanged(SubChipInstance ledChip, uint colIndex)
		{
			Synchronize();
			Simulator.ApplyModifications();
			SimChip simChip = rootSimChip?.GetSubChipFromID(ledChip.ID);
			if (editModeChip.ForwardEdit()) Simulator.Configure(simChip, new[] { colIndex });
			ledChip.InternalData[0] = colIndex;
		}

		public void DeleteChip(string chipToDeleteName)
		{
			Synchronize();
			// Direct instances have editor commands. Indirect instances must
			// be relinked after their parent definitions have been saved.
			bool simReloadRequired = ChipContainsSubchipIndirectly(ViewedChip, chipToDeleteName);

			if (ChipContainsSubChipDirectly(ViewedChip, chipToDeleteName))
			{
				// if deleted chip is a subchip of the current chip, clear undo history as it may now be invalid
				// (Todo: maybe handle more gracefully...)
				ViewedChip.UndoController.Clear();
			}


			UpdateAndSaveAffectedChips(chipLibrary.GetChipDescription(chipToDeleteName), null, true);

			// Delete chip save file, remove from library, and update project description
			Saver.DeleteChip(chipToDeleteName, description.ProjectName);
			chipLibrary.RemoveChip(chipToDeleteName);
			SetStarred(chipToDeleteName, false, false, false); // ensure removed from starred list
			EnsureChipRemovedFromCollections(chipToDeleteName);
			UpdateAndSaveProjectDescription();


			// If has deleted the chip that's currently being edited, then open a blank chip
			if (ChipDescription.NameMatch(ViewedChip.ChipName, chipToDeleteName))
			{
				CreateBlankDevChip();
			}
			else
			{
				// Remove any instances of the deleted chip from the active chip
				ViewedChip.DeleteSubchipsByName(chipToDeleteName);
				if (simReloadRequired && !IsOpening)
				{
					ViewedChip.RebuildSimulation();
				}
			}
		}

		// Test if chip's subchips (or any of their subchips, etc...) contain the target subchip
		bool ChipContainsSubchipIndirectly(DevChipInstance devChip, string targetSubchip)
		{
			var ancestors = new HashSet<string>(ChipDescription.NameComparer);
			var pending = new Queue<string>();
			pending.Enqueue(targetSubchip);
			while (pending.Count != 0)
				foreach (var parent in chipLibrary.GetDirectParentChips(pending.Dequeue()))
					if (ancestors.Add(parent.Name)) pending.Enqueue(parent.Name);
			return devChip.GetSubchips().Any(child => ancestors.Contains(child.Description.Name));
		}

		bool ChipContainsSubChipDirectly(DevChipInstance chip, string targetName)
		{
			foreach (IMoveable element in chip.Elements)
			{
				if (element is SubChipInstance s && ChipDescription.NameMatch(s.Description.Name, targetName))
				{
					return true;
				}
			}

			return false;
		}

		// A port belongs to one definition, direction and ID. Pin IDs alone
		// are not unique across the chips on a board.
		internal static HashSet<(int pin,bool source)> ChangedPorts(ChipDescription before,ChipDescription after)
		{
			var changed=new HashSet<(int,bool)>();
			void Compare(PinDescription[] previous,PinDescription[] replacement,bool source)
			{
				var compatible=new HashSet<(int,PinBitCount)>(replacement.Select(p=>(p.ID,p.BitCount)));
				foreach(var pin in previous)
					if(!compatible.Contains((pin.ID,pin.BitCount))) changed.Add((pin.ID,source));
			}
			Compare(before.InputPins,after.InputPins,false);
			Compare(before.OutputPins,after.OutputPins,true);
			return changed;
		}

		// Must be called prior to library being updated with the change
		// If deleting, new description can be left null
		void UpdateAndSaveAffectedChips(ChipDescription root_desc, ChipDescription root_descNew, bool willDelete)
		{
			// There a few ways in which chips other than the one currently being edited can be affected, and require resaving:
			// -- A chip is deleted from the library -> all chips that contain the deleted chip must be resaved with that chip and its connections removed
			// -- A chip is renamed -> all chips containing the renamed chip must be resaved with the new name applied
			// -- A chip is saved after removing an input/output pin -> all chips contained the edited chip must be resaved with affected connections removed


			ChipDescription[] affectedChips = chipLibrary.GetDirectParentChips(root_desc.Name);
			bool willRename = !willDelete && !ChipDescription.NameMatch(root_desc.Name, root_descNew.Name);

			var changed = willDelete ? null : ChangedPorts(root_desc,root_descNew);
			if (!willDelete && !willRename && changed.Count==0) return;

			foreach (ChipDescription desc in affectedChips)
			{
				bool anyChanges = willDelete | willRename;


				(DevChipInstance devChip, bool anyElementFailedToLoad) = DevChipInstance.LoadFromDescriptionTest(desc, chipLibrary);

				anyChanges |= anyElementFailedToLoad;

				if (willDelete)
				{
					devChip.DeleteSubchipsByName(root_desc.Name);
				}
				else
				{
					var ids=new HashSet<int>(chipLibrary.GetChildIds(desc,root_desc.Name));
					anyChanges |= devChip.RemoveIncompatibleWires(ids,changed,root_descNew);
				}

				if (anyChanges)
				{
					ChipDescription updatedDesc = DescriptionCreator.CreateChipDescription(devChip);

					if (willRename)
					{
						for (int i = 0; i < updatedDesc.SubChips.Length; i++)
						{
							if (ChipDescription.NameMatch(updatedDesc.SubChips[i].Name, root_desc.Name))
							{
								updatedDesc.SubChips[i].Name = root_descNew.Name;
							}
						}
					}

					Saver.SaveChip(updatedDesc, this.description.ProjectName);
					chipLibrary.NotifyChipSaved(updatedDesc);
				}
			}
		}


		public void ToggleGridDisplay()
		{
			description.Prefs_GridDisplayMode = 1 - description.Prefs_GridDisplayMode;
		}

		public bool ShouldSnapToGrid => KeyboardShortcuts.SnapModeHeld || (description.Prefs_Snapping == 1 && ShowGrid) || description.Prefs_Snapping == 2;
		public bool ForceStraightWires => KeyboardShortcuts.StraightLineModeHeld || (description.Prefs_StraightWires == 1 && ShowGrid) || description.Prefs_StraightWires == 2;

		public void RestartSimulation()
		{
			Synchronize();
			description.Prefs_SimPaused = true;
			Simulator.ApplyModifications();
			Simulator.Reset(description.DeterministicSeed);
			rootSimChip?.Restart();
			if (IsOpening) { opening = null; RefreshOpening(); }
			CompletedTick = 0;
			budget = new TickBudget();
			queuedRequests=0;
			recording=false;
			simPausedSingleStepCounter = 0;
			advanceSingleSimStep = false;
		}

		public void NotifyExit()
		{
			using (EnterFrame())
			{
				simThreadActive = false;
				opening = null;
				preparedLibrary = null;
			}
			if (!Monitor.IsEntered(Boundary)) JoinIfStopped();
		}

		internal void JoinIfStopped()
		{
			if (simThreadActive || simThread == null) return;
			simThread.Join();
			simThread = null;
			Simulator.Reset();
		}

		// Only the worker owns the simulation graph outside the boundary.
		// Rendering keeps the last published view. Synchronous readers wait
		// for runningBatch just as they do during a simulation tick.
		bool ApplyPendingEdits()
		{
			if (!Simulator.PendingEdits) return true;
			if (!BackgroundEdits || IsOpening)
			{
				Simulator.ApplyModifications();
				return true;
			}
			var owner=editModeChip;
			long version=owner.EditVersion;
			int count=Simulator.PendingEditCount;
			publicationRequested=true;
			runningBatch=true;
			Monitor.Exit(Boundary);
			try
			{
#if SIM_TEST || UNITY_EDITOR
				EditBarrier?.Invoke();
#endif
				Simulator.ApplyModifications(count);
			}
			finally
			{
				Monitor.Enter(Boundary);
				runningBatch=false;
				Monitor.PulseAll(Boundary);
			}
			if (!simThreadActive) return false;
			if (owner==editModeChip && version==owner.EditVersion && !Simulator.PendingEdits) return true;
#if SIM_TEST || UNITY_EDITOR
			MergedEditBatches++;
#endif
			// Finish the newer delta before publishing or advancing time.
			return false;
		}

		void SimThread()
		{
			var timer = Stopwatch.StartNew();
			double previous = 0;
			while (true)
			{
				lock (Boundary)
				{
					while (simThreadActive && (Volatile.Read(ref waitingForFrame) != 0 || synchronousRequests != 0))
						Monitor.Wait(Boundary);
					if (!simThreadActive) return;
					try
					{
						if (!ApplyPendingEdits()) continue;
						if (IsOpening)
						{
							if (opening == null || !opening.Current(this) || opening.Failed) Monitor.Wait(Boundary);
							else BuildOpening(opening);
							continue;
						}
						Simulator.stepsPerClockTransition = Math.Max(0, stepsPerClockTransition);
						Simulator.Model = description.Propagation;
						Simulator.Pack = description.ExperimentalPack64;
						if (!Simulator.IsPrepared(rootSimChip))
						{
							// UI edits are queued while the worker owns the mutable graph.
							// Re-enter through ApplyModifications before taking the first step.
							var rebuilding=rootSimChip;
							runningBatch=true;
							Monitor.Exit(Boundary);
							try { Simulator.Prepare(rebuilding); }
							finally
							{
								Monitor.Enter(Boundary);
								runningBatch=false;
								Monitor.PulseAll(Boundary);
							}
							budget.Suspend();
							continue;
						}
						SimKeyboardHelper.Keys = pendingKeys;
						CaptureCommands();
						if (queuedRequests>0) { if (recording) journal.Record("request",queuedRequests); queuedRequests=0; }
						double now = timer.Elapsed.TotalSeconds;
						int count = budget.Poll(description.Pace, targetTicksPerSecond, simPaused, now-previous);
						previous = now;
						bool single = advanceSingleSimStep;
						advanceSingleSimStep = false;
						if (single) { count = 1; if (recording) journal.Record("single", 1); }
						if (count == 0)
						{
							if (publicationRequested) PublishView();
							stats.Add(now, 0, 0);
							Simulator.UpdateInPausedState();
							Monitor.Wait(Boundary, budget.WaitMs);
							continue;
						}
						var root = rootSimChip;
						var audio = audioState.simAudio;
						Simulator.LatchInputs(root, inputPins, recording ? null : inputChanges);
						runningBatch = true;
						int completed;
						Monitor.Exit(Boundary);
						try
						{
							completed = Simulator.RunBatch(root, null, audio, count, ref synchronousRequests);
						}
						finally
						{
							Monitor.Enter(Boundary);
							runningBatch = false;
							Monitor.PulseAll(Boundary);
						}
						CompletedTick = Simulator.simulationFrame;
						if (single) simPausedSingleStepCounter++;
						else { simPausedSingleStepCounter = 0; budget.Complete(completed); }
						stats.Add(now, completed, timer.Elapsed.TotalSeconds-now);
						if (publicationRequested && !Simulator.PendingEdits) PublishView();
					}
					catch (Exception e)
					{
						Diagnostic = e.ToString();
						description.Prefs_SimPaused = true;
						budget.Suspend();
						Monitor.Wait(Boundary);
					}
				}
				Thread.Yield();
			}
		}

		void Debug_RunMainThreadSimStep()
		{
			Simulator.stepsPerClockTransition = stepsPerClockTransition;
			Simulator.ApplyModifications();
			Simulator.RunSimulationStep(rootSimChip, inputPins, audioState.simAudio);
			Simulator.RestoreViews();
			ViewedChip.UpdateStateFromSim(ViewedSimChip, !CanEditViewedChip);
		}

		public void UpdateAndSaveProjectDescription()
		{
			ProjectDescription newDesc = description;
			newDesc.AllCustomChipNames = chipLibrary.GetAllCustomChipNames();
			UpdateAndSaveProjectDescription(newDesc);
		}

		public void UpdateAndSaveProjectDescription(ProjectDescription editedProjectDesc)
		{
			description = editedProjectDesc;
			SaveCurrentProjectDescription();
		}

		public void SaveCurrentProjectDescription()
		{
			Saver.SaveProjectDescription(description);
		}

		public void RenameCollection(int collectionIndex, string nameNew, bool autoSave = true)
		{
			ChipCollection collection = description.ChipCollections[collectionIndex];
			RenameStarred(nameNew, collection.Name, true, false);
			collection.Name = nameNew;
			collection.UpdateDisplayStrings();

			if (autoSave) SaveCurrentProjectDescription();
		}

		// Rename starred chip/collection (if is starred)
		public void RenameStarred(string nameNew, string nameOld, bool isCollection, bool autoSave = true)
		{
			List<StarredItem> starred = description.StarredList;
			bool modified = false;
			for (int i = 0; i < starred.Count; i++)
			{
				if (starred[i].IsCollection == isCollection && ChipDescription.NameMatch(starred[i].Name, nameOld))
				{
					starred[i] = new StarredItem(nameNew, isCollection);
					modified = true;
					break;
				}
			}

			if (autoSave && modified) SaveCurrentProjectDescription();
		}

		public void SetStarred(string chipName, bool star, bool isCollection, bool autoSave = true)
		{
			List<StarredItem> starred = description.StarredList;
			bool alreadyStarred = false;
			bool modified = false;

			for (int i = 0; i < starred.Count; i++)
			{
				if (starred[i].IsCollection == isCollection && ChipDescription.NameMatch(chipName, starred[i].Name))
				{
					if (!star)
					{
						modified = true;
						starred.RemoveAt(i);
					}

					alreadyStarred = true;
					break;
				}
			}

			if (star && !alreadyStarred)
			{
				modified = true;
				starred.Add(new StarredItem(chipName, isCollection));
			}

			if (autoSave && modified) SaveCurrentProjectDescription();
		}

		void EnsureChipRenamedInCollections(string chipNameOld, string chipNameNew)
		{
			foreach (ChipCollection collection in description.ChipCollections)
			{
				for (int i = 0; i < collection.Chips.Count; i++)
				{
					if (ChipDescription.NameMatch(collection.Chips[i], chipNameOld))
					{
						collection.Chips[i] = chipNameNew;
						return;
					}
				}
			}
		}

		void EnsureChipRemovedFromCollections(string chipNameToRemove)
		{
			foreach (ChipCollection collection in description.ChipCollections)
			{
				for (int i = 0; i < collection.Chips.Count; i++)
				{
					if (ChipDescription.NameMatch(collection.Chips[i], chipNameToRemove))
					{
						collection.Chips.RemoveAt(i);
						return;
					}
				}
			}
		}
	}
}
