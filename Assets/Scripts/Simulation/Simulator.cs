using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using DLS.Description;
using DLS.Game;


namespace DLS.Simulation
{
	public static class Simulator
	{
		public static SimulationRandom rng = new(1);
		public static PropagationModel Model;
		public static bool Pack;
		internal static bool ForceFull;
		internal static bool ShareSignals=true, FastConflicts=true;
		internal static bool UseTables=true, Direct=true, DenseReference, Native=true, Burst=true;
		static SnapshotReference reference;
		internal static EventPlan Plan;
		internal static int ActiveSeed;
		internal static long Revision;
		static bool dirty=true, packed;
		static PropagationModel activeModel;
		static DevPinInstance[] external;
		static SimPin[] mapped;
		static SimChip[] stack;
		static int[] remaining;
		internal static void RestoreViews() => Plan?.RestoreViews();
#if SIM_TEST || UNITY_EDITOR
        internal static Action EditFault;
#endif
        internal static long RecoveredEdits;
        internal static void RecoverEdit(EventPlan old,bool priorOrder,bool priorDirty)
        {
            external=null;
            dirty=priorDirty;
            needsOrderPass=priorOrder;
            if(old!=null && !priorDirty)
            {
                Plan=old.Recover();
                old.Dispose();
            }
            RecoveredEdits++;
        }

        internal static long ExpandedRoots, UnsupportedEdits;
        internal static string LastExpansion;
        static void OpenEditableRoot(SimChip root)
        {
            if(!EventPlan.LocalEnabled || !IsPrepared(root) || Plan==null || !Plan.CollapsedRoot) return;
            // One compiled operation owns every signal in this root. Replay
            // its hidden samples before replacing it by editable boundaries.
            var original=Plan;
            original.RestoreViews();
            if(root.ImageView) DefinitionCompiler.Materialize(root);
            Plan=new EventPlan(root,Model==PropagationModel.Snapshot,editableRoot:true);
            original.Dispose();
            ExpandedRoots++;
            LastExpansion="root edit -> sole compiled operation -> all root signals";
            needsOrderPass=true;
            external=null;
        }

        internal static void RefreshDependencies(SimChip owner,ChipLibrary library,SubChipDescription[] affected)
        {
            modificationQueue.Enqueue(new SimModifyCommand {
                type=SimModifyCommand.ModificationType.RefreshDependencies,
                modifyTarget=owner, lib=library, dependencies=affected
            });
        }

        internal static void ReserveDepth(int depth)
        {
            if(Model!=PropagationModel.SimpleDLS || stack.Length>=depth) return;
            stack=new SimChip[depth];
            remaining=new int[depth];
        }

        internal static bool TryRelink(SimChip root,Definition updated)
        {
            if(!IsPrepared(root) || Plan==null) return false;
            if(Plan.CollapsedRoot && root.Template?.Hash==updated.Hash &&
               ChipDescription.NameMatch(root.Template.Source.Name,updated.Source.Name)) return true;
            OpenEditableRoot(root);
            using var tx=EditTransaction.Begin(dirty);
            bool applied;
            try
            {
                ReserveDepth(updated.Depth);
                applied=Plan.TryRelink(updated);
                if(applied) Plan.PublishOrderedWork();
            }
            catch { tx.Rollback(); throw; }
            if(!applied)
            {
                LastExpansion=Plan.EditFallback;
                UnsupportedEdits++;
                tx.Rollback();
                return false;
            }
            if(Plan.RelinkedWires!=0 || Plan.RelinkedRemovals!=0 ||
               Plan.RelinkedAdditions!=0 || Plan.RelinkedPorts!=0)
            {
                if(Plan.RelinkedPorts!=0) external=null;
                needsOrderPass=true;
                Revision++;
            }
            return true;
        }
		[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
		internal static bool IsPrepared(SimChip root) => root==prevRootSimChip && !dirty && Model==activeModel && Pack==packed;
		internal static bool Prepare(SimChip root,EventPlan prepared=null,int preparedDepth=0)
		{
			if (IsPrepared(root)) return false;
			bool snapshot=Model==PropagationModel.Snapshot;
            // An unopened native subtree has no editor objects to carry its
            // previous outputs into Snapshot. Replay the last sampled operands
            // before the new plan reads the individual gate states.
            if(root==prevRootSimChip && Model!=activeModel) Plan?.RestoreViews();
            if(DenseReference) DefinitionCompiler.MaterializeImages(root);
            else if(root.ImageView && !DefinitionCompiler.CanExecuteImage(root.Template))
                DefinitionCompiler.Materialize(root);
			bool order=dirty || prevRootSimChip!=root || activeModel!=Model;
			Plan?.DetachSignals();
			var newReference = snapshot && DenseReference ? new SnapshotReference(root) : null;
			var newPlan = DenseReference ? null : prepared ?? new EventPlan(root,snapshot);
			Plan?.Dispose();
			reference=newReference;
			Plan=newPlan;
			prevRootSimChip=root;
			external=null;
			root.IndexView();
			activeModel=Model;
			packed=Pack;
			dirty=false;
			needsOrderPass |= order;
			if (!snapshot)
			{
				int depth=preparedDepth>0 ? preparedDepth : Depth(root);
				stack=new SimChip[depth];
				remaining=new int[depth];
			}
			return true;
		}

		internal static int Depth(SimChip c)
		{
			if(c.Closed || c.ImageView) return c.Template.Depth;
			int max=0;
			foreach(var child in c.SubChips) if (!child.IsBuiltin) max=Math.Max(max,Depth(child));
			return max+1;
		}

		public static int RunBatch(SimChip root, DevPinInstance[] inputs, SimAudio audio, int count)
		{
			int noWaiters = 0;
			return RunBatch(root, inputs, audio, count, ref noWaiters);
		}

		internal static int RunBatch(SimChip root, DevPinInstance[] inputs, SimAudio audio, int count, ref int synchronousRequests)
		{
			CheckCallbackState(root);
			long start = Stopwatch.GetTimestamp();
			int done = 0;
			if(inputs==null && count>1 && !needsOrderPass && !ForceFull && !DenseReference &&
			   IsPrepared(root) && audio.Idle && simulationFrame<long.MaxValue && Plan?.PrepareMixedBatch()==true)
			{
				int limit=(int)Math.Min(Math.Min(count,256),long.MaxValue-simulationFrame);
				audioState=audio;
				NoteHash=0;
				done=Plan.RunMixed(limit,ref synchronousRequests,start);
				UpdateAudioState();
				return done;
			}
			if (inputs==null && count>1 && !needsOrderPass && !ForceFull && !DenseReference &&
				IsPrepared(root) && Plan?.CanBatch==true && audio.Idle && simulationFrame<long.MaxValue)
			{
				int limit=(int)Math.Min(Math.Min(count,256),long.MaxValue-simulationFrame);
				done=Plan.RunTicks(limit,ref synchronousRequests,out uint last);
				audioState=audio;
				NoteHash=0;
				InitialPcg=pcg_rngState=last;
				simulationFrame+=done;
				canDynamicReorderThisFrame=(simulationFrame-1)%100==0;
				UpdateAudioState();
				return done;
			}
			while (done < count && done < 256)
			{
				if (simulationFrame == long.MaxValue)
				{
					if (done > 0) break;
					throw new InvalidOperationException("Simulation reached the 64-bit tick limit.");
				}
				Step(root, inputs, audio,done>0 && inputs==null && EventPlan.InputEvents);
				done++;
				// Yield only at a completed logical tick. The caller debits
				// exactly 'done', including in deterministic mode.
				if (System.Threading.Volatile.Read(ref synchronousRequests) != 0 ||
					BatchTimeExpired(start)) break;
				if (done == 1 && count > 1 && inputs == null && !ForceFull && !DenseReference &&
					Plan.CanHoldBuses && audio.Idle && simulationFrame < long.MaxValue)
				{
					// The first step latched inputs and cleared audio. Like RunTicks,
					// update the idle audio clock on return. Keep a yield point and
					// the full public RNG and pin state at each logical tick.
					int limit = (int)Math.Min(Math.Min(count-1,255),long.MaxValue-simulationFrame);
					for (int i=0; i<limit; i++)
					{
						InitialPcg = (uint)rng.Next();
						canDynamicReorderThisFrame = simulationFrame % 100 == 0;
						Plan.HeldBusTick(InitialPcg, ++simulationFrame);
						done++;
						if (System.Threading.Volatile.Read(ref synchronousRequests) != 0 ||
							BatchTimeExpired(start)) break;
					}
					UpdateAudioState();
					break;
				}
			}
			return done;
		}

		internal static bool BatchTimeExpired(long start) =>
			Stopwatch.GetTimestamp()-start >= Stopwatch.Frequency/500;

		static readonly Stopwatch stopwatch = Stopwatch.StartNew();
		public static int stepsPerClockTransition;
		public static long simulationFrame;
		static uint pcg_rngState;
		internal static uint Pcg { get => pcg_rngState; set => pcg_rngState=value; }
		internal static uint InitialPcg;

		// When sim is first built, or whenever modified, it needs to run a less efficient pass in which the traversal order of the chips is determined
		public static bool needsOrderPass;

		// Every n frames the simulation permits some random modifications to traversal order of sequential chips (to randomize outcome of race conditions)
		public static bool canDynamicReorderThisFrame;

		static SimChip prevRootSimChip;
		static double elapsedSecondsOld;
		static double deltaTime;
		static SimAudio audioState;
		internal static ulong NoteHash { get; private set; }

		// Modifications to the sim are made from the main thread, but only applied on the sim thread to avoid conflicts
		static readonly ConcurrentQueue<SimModifyCommand> modificationQueue = new();

		// The UI owns DevPinInstance. Latch player inputs once while it is
		// excluded, then run only on simulation-owned data for the batch.
		internal static void LatchInputs(SimChip rootSimChip, DevPinInstance[] inputPins, InputChanges changes=null)
		{
			bool remap=external!=inputPins;
			if (remap)
			{
				external = inputPins;
				mapped = inputPins.Length == 0 ? Array.Empty<SimPin>() : new SimPin[inputPins.Length];
				for (int i = 0; i < mapped.Length; i++)
					mapped[i] = rootSimChip.GetSimPinFromAddress(inputPins[i].Pin.Address);
			}
			if(changes!=null && EventPlan.InputEvents && Plan?.CanFreezeInputs==true)
			{
				changes.Apply(inputPins,mapped,remap);
#if SIM_TEST
                FrameProbe.Latched(mapped,simulationFrame);
#endif
				return;
			}
			for (int i = 0; i < mapped.Length; i++)
				mapped[i].State = inputPins[i].Pin.PlayerInputState;
#if SIM_TEST
            FrameProbe.Latched(mapped,simulationFrame);
#endif
		}

		public static void RunSimulationStep(SimChip rootSimChip, DevPinInstance[] inputPins, SimAudio audioState)
		{
			CheckCallbackState(rootSimChip);
			Step(rootSimChip,inputPins,audioState,false);
		}

		// An extension can produce irreversible effects before throwing. Guard
		// both entry points, including single steps after a failed native batch.
		static void CheckCallbackState(SimChip root)
		{
			if (root.CallbackFailed)
				throw new InvalidOperationException("Reset the failed logic callback before resuming");
		}

		internal static void InvokeExtension(LogicExtension extension, SimChip chip, long tick)
		{
			try { extension.Execute(chip,tick); }
			catch
			{
				if (prevRootSimChip != null) prevRootSimChip.CallbackFailed = true;
				throw;
			}
		}

		static void Step(SimChip rootSimChip, DevPinInstance[] inputPins, SimAudio audioState,bool frozen)
		{
			if (simulationFrame==long.MaxValue) throw new InvalidOperationException("64-bit tick limit");
			Simulator.audioState = audioState;
			audioState.InitFrame();
			NoteHash = 0;

			if(!IsPrepared(rootSimChip)) Prepare(rootSimChip);

			InitialPcg = pcg_rngState = (uint)rng.Next();
			canDynamicReorderThisFrame = simulationFrame % 100 == 0;
			simulationFrame++; //

			if (inputPins != null) LatchInputs(rootSimChip, inputPins);

			if (ForceFull) Plan?.Refresh();
			if (reference != null) reference.Tick();
			else if (Model == PropagationModel.Snapshot || rootSimChip.ImageView) Plan.Tick(frozen);
			else if (DenseReference || needsOrderPass || canDynamicReorderThisFrame && Plan.OrderedExtension)
			{
				if (DenseReference || !needsOrderPass || !Plan.TryStableWireTick())
				{
#if SIM_TEST || UNITY_EDITOR
                    long begin = ProfileShared ? Stopwatch.GetTimestamp() : 0;
#endif
                    bool reordered = StepOrdered(rootSimChip,needsOrderPass);
#if SIM_TEST || UNITY_EDITOR
                    long boundary = ProfileShared ? Stopwatch.GetTimestamp() : 0;
#endif
                    Plan?.AfterOrderPass(reordered);
#if SIM_TEST || UNITY_EDITOR
                    if(ProfileShared)
                    {
                        SharedOrderTicks = boundary - begin;
                        SharedBindTicks = Stopwatch.GetTimestamp() - boundary;
                    }
#endif
				}
			}
			else Plan.Tick(frozen);
			needsOrderPass=false;

			UpdateAudioState();
		}

		public static void UpdateInPausedState()
		{
			if (audioState != null)
			{
				audioState.InitFrame();
				UpdateAudioState();
			}
		}

		static void UpdateAudioState()
		{
			double elapsedSeconds = stopwatch.Elapsed.TotalSeconds;
			if (simulationFrame <= 1) deltaTime = 0;
			else deltaTime = elapsedSeconds - elapsedSecondsOld;
			elapsedSecondsOld = stopwatch.Elapsed.TotalSeconds;
			audioState.NotifyAllNotesRegistered(deltaTime);
		}

		// The stack keeps chip boundaries and partial readiness exactly as in the
		// original depth-first traversal, including the reversed local order.
#if SIM_TEST || UNITY_EDITOR
		internal static long OrderedChildren;
        internal static bool ProfileShared;
        internal static long SharedOrderTicks, SharedBindTicks;
#endif
		static bool StepOrdered(SimChip root,bool reorder)
		{
			bool changed = false;
			EventPlan.ReadyChildren index=null;
			int budget=root.SubChips.Length*2;
			bool track=reorder && root.SubChips.Length>=256 && Plan!=null && Plan.CanIndexOrder(root);
			int top=0;
			stack[0]=root;
			remaining[0]=root.SubChips.Length;
			root.Sim_PropagateInputs();
			while (top>=0)
			{
				var chip=stack[top];
				if (remaining[top]==0)
				{
					if (top>0) chip.Sim_PropagateOutputs();
					top--;
					continue;
				}
				var children=chip.SubChips;
				int i=--remaining[top];
				int pick=i;
				if (reorder)
				{
					if (top==0 && track && budget<=0)
					{
						if (index==null) index=Plan.IndexOrder(children,i+1);
						else index.UpdateTargets(children,i+1);
						pick=index.Select(children,i);
					}
					else
					{
						pick=ChooseNextSubChip(children,i+1,out int probes);
						if (top==0) budget-=probes;
					}
				}
				else if (canDynamicReorderThisFrame && i>0 && !children[i].Sim_IsReady() && RandomBool() &&
					!ChipTypeHelper.IsBusOriginType(children[i-1].ChipType)) pick=i-1;
				if (pick!=i)
				{
					changed = true;
					(children[pick],children[i])=(children[i],children[pick]);
				}
				var next=children[i];
#if SIM_TEST || UNITY_EDITOR
				OrderedChildren++;
#endif
				if (next.ImageView)
				{
					Plan.EvaluateImage(next);
					next.Sim_PropagateOutputs();
				}
				else if (next.Closed)
				{
					next.EvaluateClosed();
					next.Sim_PropagateOutputs();
				}
				else if (next.IsBuiltin)
				{
					ProcessBuiltinChip(next);
					next.Sim_PropagateOutputs();
				}
				else
				{
					next.Sim_PropagateInputs();
					stack[++top]=next;
					remaining[top]=next.SubChips.Length;
				}
			}
			return changed;
		}

		internal static void OrderExpanded(SimChip chip)
		{
			var savedStack=stack;
			var savedRemaining=remaining;
			stack=new SimChip[chip.Template.Depth];
			remaining=new int[stack.Length];
			try { StepOrdered(chip,true); }
			finally { stack=savedStack; remaining=savedRemaining; }
		}

		static int ChooseNextSubChip(SimChip[] subChips, int num, out int probes)
		{
			bool noSubChipsReady = true;
			bool isNonBusChipRemaining = false;
			int nextSubChipIndex = -1;

			// Step 2) Loop over all subchips not yet processed this frame, and process them if they are ready
			for (int i = 0; i < num; i++)
			{
				SimChip subChip = subChips[i];
				if (subChip.Sim_IsReady())
				{
					noSubChipsReady = false;
					nextSubChipIndex = i;
					break;
				}

				isNonBusChipRemaining |= !ChipTypeHelper.IsBusOriginType(subChip.ChipType);
			}

			probes=noSubChipsReady ? num : nextSubChipIndex+1;

			// Step 4) if no sub chip is ready to be processed, pick one at random (but save buses for last)
			if (noSubChipsReady)
			{
				nextSubChipIndex = rng.Next(0, num);

				// If processing in random order, save buses for last (since we must know all their inputs to display correctly)
				if (isNonBusChipRemaining)
				{
					for (int i = 0; i < num; i++)
					{
						if (!ChipTypeHelper.IsBusOriginType(subChips[nextSubChipIndex].ChipType)) break;
						nextSubChipIndex = (nextSubChipIndex + 1) % num;
					}
				}
			}

			return nextSubChipIndex;
		}

		public static void UpdateKeyboardInputFromMainThread()
		{
			SimKeyboardHelper.RefreshInputState();
		}

		public static bool RandomBool() => RandomBool(ref pcg_rngState);

		internal static bool RandomBool(ref uint state)
		{
			state = unchecked(state * 747796405 + 2891336453);
			uint result = unchecked(((state >> (int)((state >> 28) + 4)) ^ state) * 277803737);
			result = (result >> 22) ^ result;
			return result < uint.MaxValue / 2;
		}

		internal static void ProcessBuiltinChip(SimChip chip)
		{
			switch (chip.ChipType)
			{
				// ---- Process Built-in chips ----
				case ChipType.Nand:
				{
					uint nandOp = 1 ^ (chip.InputPins[0].State & chip.InputPins[1].State);
					chip.OutputPins[0].State = (ushort)(nandOp & 1);
					break;
				}
				case ChipType.Clock:
				{
					bool high = stepsPerClockTransition != 0 && ((simulationFrame / stepsPerClockTransition) & 1) == 0;
					PinState.Set(ref chip.OutputPins[0].State, high ? PinState.LogicHigh : PinState.LogicLow);
					break;
				}
				case ChipType.Pulse:
				{
					const int pulseDurationIndex = 0;
					const int pulseTicksRemainingIndex = 1;
					const int pulseInputOldIndex = 2;

					uint inputState = chip.InputPins[0].State;
					bool pulseInputHigh = PinState.FirstBitHigh(inputState);
					uint pulseTicksRemaining = chip.PulseDue < 0 ? chip.InternalState[pulseTicksRemainingIndex]
						: (uint)Math.Max(0, chip.PulseDue - simulationFrame);
					chip.InternalState[pulseTicksRemainingIndex] = pulseTicksRemaining;

					if (pulseTicksRemaining == 0)
					{
						bool isRisingEdge = pulseInputHigh && chip.InternalState[pulseInputOldIndex] == 0;
						if (isRisingEdge)
						{
							pulseTicksRemaining = chip.InternalState[pulseDurationIndex];
							chip.InternalState[pulseTicksRemainingIndex] = pulseTicksRemaining;
						}
					}

					chip.PulseDue = pulseTicksRemaining == 0 || simulationFrame > long.MaxValue - pulseTicksRemaining
						? -1 : simulationFrame + pulseTicksRemaining;
					uint outputState = PinState.LogicLow;
					if (pulseTicksRemaining > 0)
					{
						chip.InternalState[1]--;
						outputState = PinState.LogicHigh;
					}
					else if (PinState.GetTristateFlags(inputState) != 0)
					{
						PinState.SetAllDisconnected(ref outputState);
					}

					chip.OutputPins[0].State = outputState;
					chip.InternalState[pulseInputOldIndex] = pulseInputHigh ? 1u : 0;

					break;
				}
				case ChipType.Split_4To1Bit:
				{
					uint inState4Bit = chip.InputPins[0].State;
					chip.OutputPins[0].State = (inState4Bit >> 3) & PinState.SingleBitMask;
					chip.OutputPins[1].State = (inState4Bit >> 2) & PinState.SingleBitMask;
					chip.OutputPins[2].State = (inState4Bit >> 1) & PinState.SingleBitMask;
					chip.OutputPins[3].State = (inState4Bit >> 0) & PinState.SingleBitMask;
					break;
				}
				case ChipType.Merge_1To4Bit:
				{
					uint stateA = chip.InputPins[3].State & PinState.SingleBitMask; // lsb
					uint stateB = chip.InputPins[2].State & PinState.SingleBitMask;
					uint stateC = chip.InputPins[1].State & PinState.SingleBitMask;
					uint stateD = chip.InputPins[0].State & PinState.SingleBitMask;
					chip.OutputPins[0].State = stateA | stateB << 1 | stateC << 2 | stateD << 3;
					break;
				}
				case ChipType.Merge_1To8Bit:
				{
					uint stateA = chip.InputPins[7].State & PinState.SingleBitMask; // lsb
					uint stateB = chip.InputPins[6].State & PinState.SingleBitMask;
					uint stateC = chip.InputPins[5].State & PinState.SingleBitMask;
					uint stateD = chip.InputPins[4].State & PinState.SingleBitMask;
					uint stateE = chip.InputPins[3].State & PinState.SingleBitMask;
					uint stateF = chip.InputPins[2].State & PinState.SingleBitMask;
					uint stateG = chip.InputPins[1].State & PinState.SingleBitMask;
					uint stateH = chip.InputPins[0].State & PinState.SingleBitMask;
					chip.OutputPins[0].State = stateA | stateB << 1 | stateC << 2 | stateD << 3 | stateE << 4 | stateF << 5 | stateG << 6 | stateH << 7;
					break;
				}
				case ChipType.Merge_4To8Bit:
				{
					SimPin in4A = chip.InputPins[0];
					SimPin in4B = chip.InputPins[1];
					SimPin out8 = chip.OutputPins[0];
					PinState.Set8BitFrom4BitSources(ref out8.State, in4B.State, in4A.State);
					break;
				}
				case ChipType.Split_8To4Bit:
				{
					SimPin in8 = chip.InputPins[0];
					SimPin out4A = chip.OutputPins[0];
					SimPin out4B = chip.OutputPins[1];
					PinState.Set4BitFrom8BitSource(ref out4A.State, in8.State, false);
					PinState.Set4BitFrom8BitSource(ref out4B.State, in8.State, true);
					break;
				}
				case ChipType.Split_8To1Bit:
				{
					uint in8 = chip.InputPins[0].State;
					chip.OutputPins[0].State = (in8 >> 7) & PinState.SingleBitMask;
					chip.OutputPins[1].State = (in8 >> 6) & PinState.SingleBitMask;
					chip.OutputPins[2].State = (in8 >> 5) & PinState.SingleBitMask;
					chip.OutputPins[3].State = (in8 >> 4) & PinState.SingleBitMask;
					chip.OutputPins[4].State = (in8 >> 3) & PinState.SingleBitMask;
					chip.OutputPins[5].State = (in8 >> 2) & PinState.SingleBitMask;
					chip.OutputPins[6].State = (in8 >> 1) & PinState.SingleBitMask;
					chip.OutputPins[7].State = (in8 >> 0) & PinState.SingleBitMask;
					break;
				}
				case ChipType.TriStateBuffer:
				{
					SimPin dataPin = chip.InputPins[0];
					SimPin enablePin = chip.InputPins[1];
					SimPin outputPin = chip.OutputPins[0];

					if (PinState.FirstBitHigh(enablePin.State)) outputPin.State = dataPin.State;
					else PinState.SetAllDisconnected(ref outputPin.State);

					break;
				}
				case ChipType.Key:
				{
					bool isHeld = SimKeyboardHelper.KeyIsHeld((char)chip.InternalState[0]);
					chip.OutputPins[0].State = isHeld ? PinState.LogicHigh : PinState.LogicLow;
					break;
				}
				case ChipType.DisplayRGB:
				{
					const uint addressSpace = 256;
					uint addressPin = chip.InputPins[0].State;
					uint redPin = chip.InputPins[1].State;
					uint greenPin = chip.InputPins[2].State;
					uint bluePin = chip.InputPins[3].State;
					uint resetPin = chip.InputPins[4].State;
					uint writePin = chip.InputPins[5].State;
					uint refreshPin = chip.InputPins[6].State;
					uint clockPin = chip.InputPins[7].State;

					// Detect clock rising edge
					bool clockHigh = PinState.FirstBitHigh(clockPin);
					bool isRisingEdge = clockHigh && chip.InternalState[^1] == 0;
					chip.InternalState[^1] = clockHigh ? 1u : 0;

					if (isRisingEdge)
					{
						// Clear back buffer
						if (PinState.FirstBitHigh(resetPin))
						{
							for (int i = 0; i < addressSpace; i++)
							{
								chip.InternalState[i + addressSpace] = 0;
							}
						}
						// Write to back-buffer
						else if (PinState.FirstBitHigh(writePin))
						{
							uint addressIndex = (byte)addressPin + addressSpace;
							uint data = (uint)(PinState.GetBitStates(redPin) | (PinState.GetBitStates(greenPin) << 4) | (PinState.GetBitStates(bluePin) << 8));
							chip.InternalState[addressIndex] = data;
						}

						// Copy back-buffer to display buffer
						if (PinState.FirstBitHigh(refreshPin))
						{
							for (int i = 0; i < addressSpace; i++)
							{
								chip.InternalState[i] = chip.InternalState[i + addressSpace];
							}
						}
					}

					// Output current pixel colour
					uint colData = chip.InternalState[(byte)addressPin];
					chip.OutputPins[0].State = (ushort)((colData >> 0) & 0b1111); // red
					chip.OutputPins[1].State = (ushort)((colData >> 4) & 0b1111); // green
					chip.OutputPins[2].State = (ushort)((colData >> 8) & 0b1111); // blue

					break;
				}
				case ChipType.DisplayDot:
				{
					const uint addressSpace = 256;
					uint addressPin = chip.InputPins[0].State;
					uint pixelInputPin = chip.InputPins[1].State;
					uint resetPin = chip.InputPins[2].State;
					uint writePin = chip.InputPins[3].State;
					uint refreshPin = chip.InputPins[4].State;
					uint clockPin = chip.InputPins[5].State;

					// Detect clock rising edge
					bool clockHigh = PinState.FirstBitHigh(clockPin);
					bool isRisingEdge = clockHigh && chip.InternalState[^1] == 0;
					chip.InternalState[^1] = clockHigh ? 1u : 0;

					if (isRisingEdge)
					{
						// Clear back buffer
						if (PinState.FirstBitHigh(resetPin))
						{
							for (int i = 0; i < addressSpace; i++)
							{
								chip.InternalState[i + addressSpace] = 0;
							}
						}
						// Write to back-buffer
						else if (PinState.FirstBitHigh(writePin))
						{
							uint addressIndex = (byte)addressPin + addressSpace;
							uint data = PinState.GetBitStates(pixelInputPin);
							chip.InternalState[addressIndex] = data;
						}

						// Copy back-buffer to display buffer
						if (PinState.FirstBitHigh(refreshPin))
						{
							for (int i = 0; i < addressSpace; i++)
							{
								chip.InternalState[i] = chip.InternalState[i + addressSpace];
							}
						}
					}

					// Output current pixel colour
					ushort pixelState = (ushort)chip.InternalState[(byte)addressPin];
					chip.OutputPins[0].State = pixelState;

					break;
				}
				case ChipType.dev_Ram_8Bit:
				{
					int address = (byte)chip.InputPins[0].State;
					uint dataPin = chip.InputPins[1].State;
					uint writeEnablePin = chip.InputPins[2].State;
					uint resetPin = chip.InputPins[3].State;
					uint clockPin = chip.InputPins[4].State;

					// Detect clock rising edge
					bool clockHigh = PinState.FirstBitHigh(clockPin);
					bool isRisingEdge = clockHigh && chip.InternalState[^1] == 0;
					chip.InternalState[^1] = clockHigh ? 1u : 0;

					// Write/Reset on rising edge
					if (isRisingEdge)
					{
						if (PinState.FirstBitHigh(resetPin))
						{
							for (int i = 0; i < 256; i++)
							{
								chip.InternalState[i] = 0;
							}
						}
						else if (PinState.FirstBitHigh(writeEnablePin))
						{
							chip.InternalState[address] = PinState.GetBitStates(dataPin);
						}
					}

					if (chip.LastReadAddress != address || isRisingEdge &&
						(PinState.FirstBitHigh(resetPin) || PinState.FirstBitHigh(writeEnablePin)))
					{
						chip.LastReadAddress = address;
						chip.OutputPins[0].State = (ushort)chip.InternalState[address];
					}

					break;
				}
				case ChipType.Rom_256x16:
				{
					const int ByteMask = 0b11111111;
					uint address = (byte)chip.InputPins[0].State;
					uint data = chip.InternalState[address];
					chip.OutputPins[0].State = (ushort)((data >> 8) & ByteMask);
					chip.OutputPins[1].State = (ushort)(data & ByteMask);
					break;
				}
				case ChipType.Buzzer:
				{
					int freqIndex = (byte)chip.InputPins[0].State;
					int volumeIndex = PinState.GetBitStates(chip.InputPins[1].State);
					NoteHash = (NoteHash * 1099511628211UL) ^ ((ulong)freqIndex << 32) ^ (uint)volumeIndex;
					audioState.RegisterNote(freqIndex, (uint)volumeIndex);
					break;
				}
				// ---- Bus types ----
				default:
				{
					if (chip.Template?.Extension is { } extension) InvokeExtension(extension,chip,simulationFrame);
					else if (ChipTypeHelper.IsBusOriginType(chip.ChipType))
					{
						SimPin inputPin = chip.InputPins[0];
						PinState.Set(ref chip.OutputPins[0].State, inputPin.State);
					}

					break;
				}
			}
		}

		public static SimChip BuildSimChip(ChipDescription chipDesc, ChipLibrary library)
		{
			return BuildSimChip(chipDesc, library, -1, null);
		}

		public static SimChip BuildSimChip(ChipDescription chipDesc, ChipLibrary library, int subChipID, uint[] internalState)
		{
			var def = library.Compiler.Compile(chipDesc, library.TryGetChipDescription(chipDesc.Name ?? "", out var saved) && saved == chipDesc);
			return DefinitionCompiler.Instantiate(def, subChipID, internalState);
		}

		internal static string CacheWarning;

		public static void AddPin(SimChip simChip, int pinID, bool isInputPin, int width)
		{
			SimModifyCommand command = new()
			{
				type = SimModifyCommand.ModificationType.AddPin,
				modifyTarget = simChip,
				simPinToAdd = new SimPin(pinID, isInputPin, simChip, width),
				pinIsInputPin = isInputPin
			};
			modificationQueue.Enqueue(command);
		}

		public static void RemovePin(SimChip simChip, int pinID)
		{
			SimModifyCommand command = new()
			{
				type = SimModifyCommand.ModificationType.RemovePin,
				modifyTarget = simChip,
				removePinID = pinID
			};
			modificationQueue.Enqueue(command);
		}

		public static void AddSubChip(SimChip simChip, ChipDescription desc, ChipLibrary chipLibrary, int subChipID, uint[] subChipInternalData)
		{
			SimModifyCommand command = new()
			{
				type = SimModifyCommand.ModificationType.AddSubchip,
				modifyTarget = simChip,
				chipDesc = desc,
				lib = chipLibrary,
				subChipID = subChipID,
				subChipInternalData = (uint[])subChipInternalData?.Clone()
			};
			modificationQueue.Enqueue(command);
		}

		public static void AddConnection(SimChip simChip, PinAddress source, PinAddress target)
		{
			SimModifyCommand command = new()
			{
				type = SimModifyCommand.ModificationType.AddConnection,
				modifyTarget = simChip,
				sourcePinAddress = source,
				targetPinAddress = target
			};
			modificationQueue.Enqueue(command);
		}

		public static void RemoveConnection(SimChip simChip, PinAddress source, PinAddress target)
		{
			SimModifyCommand command = new()
			{
				type = SimModifyCommand.ModificationType.RemoveConnection,
				modifyTarget = simChip,
				sourcePinAddress = source,
				targetPinAddress = target
			};
			modificationQueue.Enqueue(command);
		}

		public static void RemoveSubChip(SimChip simChip, int id)
		{
			SimModifyCommand command = new()
			{
				type = SimModifyCommand.ModificationType.RemoveSubChip,
				modifyTarget = simChip,
				removeSubChipID = id
			};
			modificationQueue.Enqueue(command);
		}

		// Note: this should only be called from the sim thread
		public static void Configure(SimChip chip, uint[] data)
		{
			modificationQueue.Enqueue(new SimModifyCommand { type = SimModifyCommand.ModificationType.Configure,
				modifyTarget = chip, subChipInternalData = (uint[])data.Clone() });
		}

		internal static bool GroupEdits=Array.IndexOf(Environment.GetCommandLineArgs(),"-separateChildEdits")<0;
		static bool ChangesChildren(SimModifyCommand command) =>
			command.type is SimModifyCommand.ModificationType.AddSubchip or SimModifyCommand.ModificationType.RemoveSubChip;

		internal static bool PendingEdits => !modificationQueue.IsEmpty;
		internal static int PendingEditCount => modificationQueue.Count;
		public static void ApplyModifications() => ApplyModifications(PendingEditCount);

		// One consumer owns the scratch space. A staged child has its own pin
		// identities, even if it reuses the numeric ID of a removed child.
		static readonly List<SimModifyCommand> edits = new();
		static readonly Dictionary<(SimChip owner,int id),SimChip> stagedChildren = new();
		static readonly Dictionary<(SimChip owner,int id),SimPin> stagedPorts = new();
		static readonly Dictionary<(SimPin source,SimPin target),int> stagedWires = new();
		static readonly Dictionary<SimPin,int> degreeChanges = new();
		static readonly HashSet<SimChip> retired = new();

		static SimulationRandom StageEdits(SimulationRandom random,out (SimPin source,SimPin target) singleWire)
		{
			singleWire=default;
			void RequireDisconnected(SimPin pin,bool source)
			{
				int degree=source ? pin.ConnectedTargetPins.Length : pin.numInputConnections;
				if(degree+degreeChanges.GetValueOrDefault(pin)!=0)
					throw new InvalidOperationException("Remove external wires before deleting a connected port");
			}
			for(int i=0;i<edits.Count;i++)
			{
				var cmd=edits[i];
				var owner=cmd.modifyTarget;
				if(owner.IsRetired(retired))
				{
					cmd.skip=true;
					edits[i]=cmd;
					continue;
				}
				// Image projections have no live wires to validate until the
				// saved bindings have been materialized.
				if(owner.ImageView)
				{
					if(prevRootSimChip==owner) Plan?.RestoreViews();
					DefinitionCompiler.Materialize(owner);
				}
				SimChip Child(int id) => stagedChildren.TryGetValue((owner,id),out var child)
					? child : owner.TryGetSubChipFromID(id).chip;
				SimPin Port(int id) => stagedPorts.TryGetValue((owner,id),out var pin)
					? pin : owner.IndexedPort(id);
				SimPin Endpoint(PinAddress address)
				{
					int id=address.PinOwnerID;
					if(stagedPorts.TryGetValue((owner,id),out var pin) && pin!=null) return pin;
					if(stagedChildren.TryGetValue((owner,id),out var child) && child!=null)
					{
						foreach(var p in child.InputPins) if(p.ID==address.PinID) return p;
						foreach(var p in child.OutputPins) if(p.ID==address.PinID) return p;
					}
					else if(!stagedChildren.ContainsKey((owner,id)) && !stagedPorts.ContainsKey((owner,id)))
						return owner.GetSimPinFromAddress(address);
					throw new InvalidOperationException("Wire references a retired port");
				}
				bool only=EventPlan.LocalDrivers && edits.Count==1;
				switch(cmd.type)
				{
					case SimModifyCommand.ModificationType.RefreshDependencies:
						break;
					case SimModifyCommand.ModificationType.Configure:
						if(owner.ChipType==ChipType.Rom_256x16 ? cmd.subChipInternalData.Length!=256 :
						   cmd.subChipInternalData.Length>owner.InternalState.Length)
							throw new ArgumentException("Invalid component state length");
						break;
					case SimModifyCommand.ModificationType.AddSubchip:
						if(Child(cmd.subChipID)!=null || Port(cmd.subChipID)!=null)
							throw new InvalidOperationException("Duplicate child ID");
						var desc=cmd.chipDesc;
						var definition=cmd.lib.Compiler.Compile(desc,cmd.lib.TryGetChipDescription(desc.Name??"",out var saved) && saved==desc);
						random??=rng.Fork();
						cmd.prepared=DefinitionCompiler.Instantiate(definition,cmd.subChipID,cmd.subChipInternalData,random:random);
						stagedChildren[(owner,cmd.subChipID)]=cmd.prepared;
						edits[i]=cmd;
						break;
					case SimModifyCommand.ModificationType.RemoveSubChip:
						var child=Child(cmd.removeSubChipID);
						if(child!=null)
						{
							foreach(var pin in child.InputPins) RequireDisconnected(pin,false);
							foreach(var pin in child.OutputPins) RequireDisconnected(pin,true);
							retired.Add(child);
						}
						stagedChildren[(owner,cmd.removeSubChipID)]=null;
						break;
					case SimModifyCommand.ModificationType.AddPin:
						int id=cmd.simPinToAdd.ID;
						if(Child(id)!=null || Port(id)!=null) throw new InvalidOperationException("Duplicate port ID");
						if(!only) stagedPorts[(owner,id)]=cmd.simPinToAdd;
						break;
					case SimModifyCommand.ModificationType.RemovePin:
						owner.IndexView();
						var removed=only ? owner.IndexedPort(cmd.removePinID) : Port(cmd.removePinID);
						if(removed!=null) RequireDisconnected(removed,removed.isInput);
						if(!only) stagedPorts[(owner,cmd.removePinID)]=null;
						break;
					default:
						var source=only ? owner.GetSimPinFromAddress(cmd.sourcePinAddress) : Endpoint(cmd.sourcePinAddress);
						var target=only ? owner.GetSimPinFromAddress(cmd.targetPinAddress) : Endpoint(cmd.targetPinAddress);
						if(source.Width!=target.Width || source.isInput!=(source.parentChip==owner) ||
						    target.isInput!=(target.parentChip!=owner))
							throw new InvalidOperationException("Incompatible wire endpoints");
						// No preceding command can have replaced these pins, and
						// no subsequent command can consult staged degrees.
						if(only)
						{
							if(cmd.type==SimModifyCommand.ModificationType.RemoveConnection &&
							   Array.IndexOf(source.ConnectedTargetPins,target)<0)
								throw new InvalidOperationException("Missing wire in transaction");
							singleWire=(source,target);
							break;
						}
						var pair=(source,target);
						if(!stagedWires.TryGetValue(pair,out int count))
							foreach(var destination in source.ConnectedTargetPins) if(destination==target) count++;
						int delta=cmd.type==SimModifyCommand.ModificationType.AddConnection ? 1 : -1;
						count+=delta;
						if(count<0) throw new InvalidOperationException("Missing wire in transaction");
						stagedWires[pair]=count;
						degreeChanges[source]=degreeChanges.GetValueOrDefault(source)+delta;
						degreeChanges[target]=degreeChanges.GetValueOrDefault(target)+delta;
						break;
				}
			}
			return random;
		}

		// A worker takes only the prefix captured under Project.Boundary.
		// Validate it before mutating live objects, queues or the RNG.
		static void ClearStaging()
		{
			edits.Clear();
			stagedChildren.Clear();
			stagedPorts.Clear();
			stagedWires.Clear();
			degreeChanges.Clear();
			retired.Clear();
		}

		internal static void ApplyModifications(int remaining, Func<int> nextPrefix=null)
		{
			if(remaining<=0 || !modificationQueue.TryDequeue(out var first)) return;
			if(first.type!=SimModifyCommand.ModificationType.Configure) OpenEditableRoot(first.modifyTarget);
			using var tx=EditTransaction.Begin(dirty);
			try
			{
				bool applied=false;
				SimulationRandom random=null;
				do
				{
					edits.Add(first);
					// A definition can replace children and initialize memory. Validate
					// subsequent commands against the resulting graph and RNG state.
					while(--remaining>0 && edits[^1].type!=SimModifyCommand.ModificationType.RefreshDependencies &&
					      modificationQueue.TryDequeue(out var next)) edits.Add(next);
					random=StageEdits(random,out var singleWire);
					SimChip batch=null;
					for(int i=0;i<edits.Count;i++)
					{
						var cmd=edits[i];
						if(cmd.skip) continue;
						if(cmd.type==SimModifyCommand.ModificationType.Configure) tx.SaveConfig(cmd.modifyTarget);
						else tx.Save(cmd.modifyTarget);
						if(batch!=null && (batch!=cmd.modifyTarget || !ChangesChildren(cmd)))
						{
							batch.PublishChildBatch();
							batch=null;
						}
						if(GroupEdits && batch==null && ChangesChildren(cmd) && IsPrepared(cmd.modifyTarget) &&
						   i+1<edits.Count && edits[i+1].modifyTarget==cmd.modifyTarget &&
						   ChangesChildren(edits[i+1]) && cmd.modifyTarget.BeginChildBatch())
							batch=cmd.modifyTarget;
						if(cmd.type==SimModifyCommand.ModificationType.RefreshDependencies)
						{
							random??=rng.Fork();
							if(!IsPrepared(cmd.modifyTarget) ||
							   !Plan.TryRelink(null,random,cmd.lib.Compiler,cmd.dependencies))
							{
								UnsupportedEdits++;
								LastExpansion=Plan?.EditFallback??"dependency plan changed";
								throw new InvalidOperationException(LastExpansion);
							}
							if(Plan.RelinkedWires+Plan.RelinkedRemovals+Plan.RelinkedAdditions+Plan.RelinkedPorts==0)
								continue;
							needsOrderPass=true;
							applied=true;
							continue;
						}
						ApplyModification(cmd,singleWire);
#if SIM_TEST || UNITY_EDITOR
						EditFault?.Invoke();
#endif
						applied=true;
					}
					batch?.PublishChildBatch();
					ClearStaging();
					// The worker re-enters the frame lock here. A superseding
					// prefix stays in this journal and shares the staged RNG.
					if(remaining==0) remaining=nextPrefix?.Invoke()??0;
				} while(remaining>0 && modificationQueue.TryDequeue(out first));
				tx.CheckRevision();
				Plan?.PublishOrderedWork();
				if(random!=null) rng.CopyFrom(random);
				if(applied) Revision++;
			}
			catch
			{
				// A dependency splits validation into several segments. Reject
				// the rest of this captured prefix, preserving newer UI frames.
				while(remaining-->0 && modificationQueue.TryDequeue(out _)) { }
				tx.Rollback();
				throw;
			}
			finally { ClearStaging(); }
		}

		static void ApplyModification(SimModifyCommand cmd,(SimPin source,SimPin target) singleWire)
		{
			if (cmd.type == SimModifyCommand.ModificationType.Configure)
			{
				cmd.modifyTarget.UpdateInternalState(cmd.subChipInternalData);
				Plan?.RefreshConfiguration(cmd.modifyTarget);
				return;
			}
			if(Model==PropagationModel.Snapshot) Plan?.DropSharedSchedule();
			bool prepared=IsPrepared(cmd.modifyTarget) && Plan!=null && EventPlan.LocalEnabled;
			if(cmd.type is SimModifyCommand.ModificationType.AddPin or SimModifyCommand.ModificationType.RemovePin &&
			   prepared && Plan.TryPort(cmd.modifyTarget,cmd.simPinToAdd,cmd.removePinID,needsOrderPass,out bool input))
			{
				// SimpleDLS must still publish the same sibling permutation.
				needsOrderPass=true;
				if(input) external=null;
				cmd.modifyTarget.Template=null;
				cmd.modifyTarget.Region=null;
				return;
			}
			needsOrderPass = true;
			if(cmd.type is SimModifyCommand.ModificationType.AddConnection or SimModifyCommand.ModificationType.RemoveConnection &&
			   IsPrepared(cmd.modifyTarget) && Plan!=null &&
			   Plan.TryWire(cmd.modifyTarget,cmd.sourcePinAddress,cmd.targetPinAddress,
			       cmd.type==SimModifyCommand.ModificationType.AddConnection,singleWire))
			{
				cmd.modifyTarget.Template=null;
				cmd.modifyTarget.Region=null;
				return;
			}
			if(cmd.type is SimModifyCommand.ModificationType.AddSubchip or SimModifyCommand.ModificationType.RemoveSubChip)
			{
				var added=cmd.prepared;
				bool local=IsPrepared(cmd.modifyTarget) && Plan!=null &&
					Plan.TrySection(cmd.modifyTarget,added,cmd.removeSubChipID);
                if(local && added!=null && Model==PropagationModel.SimpleDLS) ReserveDepth(1+Depth(added));
				cmd.modifyTarget.Template=null;
				cmd.modifyTarget.Region=null;
				if(!local)
				{
					if(prepared) { UnsupportedEdits++; LastExpansion=Plan.EditFallback??"section rejected"; }
					dirty=true;
					if(added!=null) cmd.modifyTarget.AddSubChip(added);
					else cmd.modifyTarget.RemoveSubChip(cmd.removeSubChipID);
				}
				return;
			}
			if(prepared) { UnsupportedEdits++; LastExpansion=Plan.EditFallback??"port rejected"; }
			dirty=true;
			cmd.modifyTarget.Template = null;
			cmd.modifyTarget.Region = null;
			if (cmd.type == SimModifyCommand.ModificationType.AddConnection)
			{
				cmd.modifyTarget.AddConnection(cmd.sourcePinAddress, cmd.targetPinAddress);
			}
			else if (cmd.type == SimModifyCommand.ModificationType.RemoveConnection)
			{
				cmd.modifyTarget.RemoveConnection(cmd.sourcePinAddress, cmd.targetPinAddress); //
			}
			else if (cmd.type == SimModifyCommand.ModificationType.AddPin)
			{
				cmd.modifyTarget.AddPin(cmd.simPinToAdd, cmd.pinIsInputPin);
			}
			else if (cmd.type == SimModifyCommand.ModificationType.RemovePin)
			{
				cmd.modifyTarget.RemovePin(cmd.removePinID);
			}
		}

		public static void Reset(int seed = 1)
		{
			ActiveSeed=seed;
			pcg_rngState=0;
			Revision++;
			if (prevRootSimChip != null) prevRootSimChip.CallbackFailed = false;
			rng = new SimulationRandom(seed);
			prevRootSimChip = null;
			Plan?.Dispose();
			Plan=null;
			stack=null;
			external=null;
			mapped=null;
			reference=null;
			dirty=true;
			needsOrderPass = true;
			audioState = null;
			simulationFrame = 0;
			modificationQueue?.Clear();
			stopwatch.Restart();
			elapsedSecondsOld = 0;
		}

		struct SimModifyCommand
		{
			public enum ModificationType
			{
				AddSubchip,
				Configure,
				RemoveSubChip,
				AddConnection,
				RemoveConnection,
				AddPin,
				RemovePin,
				RefreshDependencies
			}

			public ModificationType type;
			public SimChip modifyTarget, prepared;
			public bool skip;
			public ChipDescription chipDesc;
			public SubChipDescription[] dependencies;
			public ChipLibrary lib;
			public int subChipID;
			public uint[] subChipInternalData;
			public PinAddress sourcePinAddress;
			public PinAddress targetPinAddress;
			public SimPin simPinToAdd;
			public bool pinIsInputPin;
			public int removePinID;
			public int removeSubChipID;
		}
	}
}
