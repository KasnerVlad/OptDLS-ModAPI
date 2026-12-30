using System;
using System.Linq;
using System.Collections.Generic;
using DLS.Description;

namespace DLS.Simulation
{
	public partial class SimChip
	{
#if SIM_TEST || UNITY_EDITOR
		internal static long Instances, CreatedPins;
#endif
		public readonly ChipType ChipType;
		public readonly int ID;
		internal Definition Template;
		internal Region Region;
		internal bool Closed, CallbackFailed, Retired;
        // A precompiled pure root and its editor projections have no live wires.
        // Materialize them only when crossing into the editable representation.
        internal bool ImageView, SlotView;
        internal uint[] SlotValues;

        internal void EnsureViewChildren()
        {
            if(!(ImageView || SlotView) || SubChips.Length!=0) return;
            var children=new SimChip[Template.Children.Length];
            for(int i=0;i<children.Length;i++)
            {
                var sub=Template.Source.SubChips[i];
                var d=Template.Children[i];
                children[i]=new SimChip(d.Source,sub.ID,sub.InternalData,Array.Empty<SimChip>())
                    { Template=d, Parent=this, CreationIndex=i, ImageView=ImageView && d.Source.ChipType==ChipType.Custom,
                      SlotView=SlotView && d.Source.ChipType==ChipType.Custom };
            }
            SubChips=children;
            nextIndex=children.Length;
        }
		internal uint[] ClosedInputs;

		internal void EvaluateClosed()
		{
			ClosedInputs ??= new uint[InputPins.Length];
			for(int i=0;i<InputPins.Length;i++) ClosedInputs[i]=InputPins[i].State;
			if(!Template.Table.Apply(this,Simulator.Direct)) Template.Slots.Execute(this,false);
			for(int i=0;i<OutputPins.Length;i++)
			{
				var address=Template.Ports[Template.OutputDrivers[i]];
				OutputPins[i].latestSourceParentChipID=Template.OutputDrivers[i]<InputPins.Length ? ID : address[0];
				OutputPins[i].latestSourceID=address[1];
			}
		}
		internal int Entry, Exit;
		internal int LastReadAddress = -1;
		internal long PulseDue = -1;
		internal int CreationIndex, SnapshotOrdinal;
		int nextIndex;
		public void Restart()
		{
			CallbackFailed = false;
			numInputsReady = 0;
			Region = null;
			ClosedInputs = null;
			LastReadAddress = -1;
			PulseDue = -1;
			foreach (var p in InputPins) p.Reset(ID == -1);
			foreach (var p in OutputPins) p.Reset(false);
			if (ChipType == ChipType.dev_Ram_8Bit)
			{
				Span<byte> bytes = stackalloc byte[4];
				for (int i=0;i<256;i++) { Simulator.rng.NextBytes(bytes); InternalState[i] = BitConverter.ToUInt32(bytes); }
				InternalState[256] = 0;
			}
			if (ChipType is ChipType.DisplayRGB or ChipType.DisplayDot) Array.Clear(InternalState,0,InternalState.Length);
			if (ChipType == ChipType.Pulse) Array.Clear(InternalState,1,InternalState.Length-1);
			Array.Sort(SubChips, (a,b)=>a.CreationIndex.CompareTo(b.CreationIndex));
			foreach (var child in SubChips) child.Restart();
		}

		// Some builtin chips, such as RAM, require an internal state for memory
		// (can also be used for other arbitrary chip-specific data)
		public uint[] InternalState { get; private set; } = Array.Empty<uint>();
		public readonly bool IsBuiltin;
		public SimPin[] InputPins = Array.Empty<SimPin>();
		public int numConnectedInputs;

		public int numInputsReady;
		internal int OrderPosition;
		public SimPin[] OutputPins = Array.Empty<SimPin>();
		public SimChip[] SubChips = Array.Empty<SimChip>();


		public SimChip()
		{
			ID = -1;
		}

		public SimChip(ChipDescription desc, int id, uint[] internalState, SimChip[] subChips, SimulationRandom random=null)
		{
#if SIM_TEST || UNITY_EDITOR
			Instances++;
			CreatedPins+=desc.InputPins.Length+desc.OutputPins.Length;
#endif
			SubChips = subChips;
			foreach (var child in SubChips) { child.Parent=this; child.CreationIndex = nextIndex++; }
			ID = id;
			ChipType = desc.ChipType;
			IsBuiltin = ChipType != ChipType.Custom;

			// ---- Create pins (don't allocate unnecessarily as very many sim chips maybe created!) ----
			if (desc.InputPins.Length > 0)
			{
				InputPins = new SimPin [desc.InputPins.Length];
				for (int i = 0; i < InputPins.Length; i++)
				{
					InputPins[i] = CreateSimPinFromDescription(desc.InputPins[i], true, this);
				}
			}

			if (desc.OutputPins.Length > 0)
			{
				OutputPins = new SimPin [desc.OutputPins.Length];
				for (int i = 0; i < OutputPins.Length; i++)
				{
					OutputPins[i] = CreateSimPinFromDescription(desc.OutputPins[i], false, this);
				}
			}

			// ---- Initialize internal state ----
			const int addressSize_8Bit = 256;

			if (ChipType is ChipType.DisplayRGB)
			{
				// first 256 bits = display buffer, next 256 bits = back buffer, last bit = clock state (to allow edge-trigger behaviour)
				InternalState = new uint[addressSize_8Bit * 2 + 1];
			}
			else if (ChipType is ChipType.DisplayDot)
			{
				// first 256 bits = display buffer, next 256 bits = back buffer, last bit = clock state (to allow edge-trigger behaviour)
				InternalState = new uint[addressSize_8Bit * 2 + 1];
			}
			else if (ChipType is ChipType.dev_Ram_8Bit)
			{
				InternalState = new uint[addressSize_8Bit + 1]; // +1 for clock state (to allow edge-trigger behaviour)

				// Initialize memory contents to random state
				Span<byte> randomBytes = stackalloc byte[4];
				for (int i = 0; i < InternalState.Length - 1; i++)
				{
					(random ?? Simulator.rng).NextBytes(randomBytes);
					InternalState[i] = BitConverter.ToUInt32(randomBytes);
				}
			}
			// Load in serialized persistent state (rom data, etc.)
			else if (internalState is { Length: > 0 })
			{
				InternalState = (uint[])internalState.Clone();
			}
		}

		internal void ShareRom(uint[] image) => InternalState = image;

		public void UpdateInternalState(uint[] source)
		{
			if (ChipType == ChipType.Rom_256x16)
			{
				if (source.Length != 256) throw new ArgumentException("ROM requires 256 words.");
				InternalState = (uint[])source.Clone();
			}
			else Array.Copy(source, InternalState, source.Length);
			LastReadAddress = -1;
		}


		public void Sim_PropagateInputs()
		{
			int length = InputPins.Length;

			for (int i = 0; i < length; i++)
			{
				InputPins[i].PropagateSignal();
			}
		}

		public void Sim_PropagateOutputs()
		{
			int length = OutputPins.Length;

			for (int i = 0; i < length; i++)
			{
				OutputPins[i].PropagateSignal();
			}

			numInputsReady = 0; // Reset for next frame
		}

		public bool Sim_IsReady() => numInputsReady == numConnectedInputs;
		
		Dictionary<int, SimChip> childMap;
		Dictionary<(int owner,int id), SimPin> pinMap;
		internal SimPin IndexedPort(int id) =>
			pinMap!=null && pinMap.TryGetValue((id,0),out var pin) && pin.parentChip==this ? pin : null;

		internal void IndexView()
		{
			if (Closed && !SlotView) DefinitionCompiler.Expand(this);
            EnsureViewChildren();
			if (pinMap != null) return;
			childMap = new Dictionary<int,SimChip>();
			pinMap = new Dictionary<(int,int),SimPin>();
			foreach (var p in InputPins) pinMap[(p.ID,0)]=p;
			foreach (var p in OutputPins) pinMap[(p.ID,0)]=p;
			foreach (var c in SubChips)
			{
				childMap.Add(c.ID,c);
				foreach (var p in c.InputPins) pinMap[(c.ID,p.ID)]=p;
				foreach (var p in c.OutputPins) pinMap[(c.ID,p.ID)]=p;
			}
		}

		public (bool success, SimChip chip) TryGetSubChipFromID(int id)
		{
			IndexView();
			return (childMap.TryGetValue(id,out var c), c);
		}

		public SimChip GetSubChipFromID(int id)
		{
			(bool success, SimChip chip) = TryGetSubChipFromID(id);
			if (success) return chip;

			throw new Exception("Failed to find subchip with id " + id);
		}

		public (SimPin pin, SimChip chip) GetSimPinFromAddressWithChip(PinAddress address)
		{
			if (pinMap!=null && pinMap.TryGetValue((address.PinOwnerID,address.PinID),out var indexed))
				return (indexed,indexed.parentChip==this ? null : indexed.parentChip);
			foreach (SimChip s in SubChips)
			{
				if (s.ID == address.PinOwnerID)
				{
					foreach (SimPin pin in s.InputPins)
					{
						if (pin.ID == address.PinID) return (pin, s);
					}

					foreach (SimPin pin in s.OutputPins)
					{
						if (pin.ID == address.PinID) return (pin, s);
					}
				}
			}

			foreach (SimPin pin in InputPins)
			{
				if (pin.ID == address.PinOwnerID) return (pin, null);
			}

			foreach (SimPin pin in OutputPins)
			{
				if (pin.ID == address.PinOwnerID) return (pin, null);
			}

			throw new Exception("Failed to find pin with address: " + address.PinID + ", " + address.PinOwnerID);
		}

		public SimPin GetSimPinFromAddress(PinAddress address) => GetSimPinFromAddressWithChip(address).pin;

		// A consecutive run of structural commands already has an address
		// index. Update that index immediately, publish the ordered array once.
		List<SimChip> appended;
		bool batchChildren, removedChildren;
#if SIM_TEST || UNITY_EDITOR
		internal int ChildPublications;
		internal long PublishedChildSlots;
#endif
		internal bool BeginChildBatch()
		{
			if (pinMap == null || ImageView || Closed) return false;
			batchChildren = true;
			return true;
		}

		internal void PublishChildBatch()
		{
			batchChildren = false;
			var result = new SimChip[childMap.Count];
			int at = 0;
			if (!removedChildren)
			{
				Array.Copy(SubChips, result, SubChips.Length);
				at = SubChips.Length;
			}
			else
			{
				foreach (var child in SubChips)
					if (childMap.TryGetValue(child.ID, out var live) && live == child) result[at++] = child;
			}
			if (appended != null)
			{
				foreach (var child in appended)
					if (!removedChildren || childMap.TryGetValue(child.ID, out var live) && live == child)
						result[at++] = child;
				appended.Clear();
			}
			removedChildren = false;
			SubChips = result;
#if SIM_TEST || UNITY_EDITOR
			ChildPublications++;
			PublishedChildSlots+=SubChips.Length;
#endif
		}

		public void RemoveSubChip(int id)
		{
			SimChip removed;
			if (batchChildren)
			{
				if (!childMap.TryGetValue(id, out removed)) return;
				removedChildren = true;
			}
			else
			{
				int index=SubChips.Length-1;
				while(index>=0 && SubChips[index].ID!=id) index--;
				if(index<0) return;
				removed=SubChips[index];
				var kept=new SimChip[SubChips.Length-1];
				Array.Copy(SubChips,kept,index);
				Array.Copy(SubChips,index+1,kept,index,kept.Length-index);
				SubChips=kept;
#if SIM_TEST || UNITY_EDITOR
				ChildPublications++;
				PublishedChildSlots+=SubChips.Length;
#endif
			}
			removed.Retired=true;
			if(pinMap==null) return;
			childMap.Remove(id);
			foreach(var p in removed.InputPins) pinMap.Remove((id,p.ID));
			foreach(var p in removed.OutputPins) pinMap.Remove((id,p.ID));
		}

		internal void RetireChildren()
		{
			foreach (var child in SubChips) child.Retired=true;
			SubChips=Array.Empty<SimChip>();
			childMap.Clear();
			pinMap.Clear();
			foreach (var pin in InputPins) pinMap[(pin.ID,0)]=pin;
			foreach (var pin in OutputPins) pinMap[(pin.ID,0)]=pin;
#if SIM_TEST || UNITY_EDITOR
			ChildPublications++;
#endif
		}


		public void AddPin(SimPin pin, bool isInput)
		{
			if (isInput)
			{
				Array.Resize(ref InputPins, InputPins.Length + 1);
				InputPins[^1] = pin;
			}
			else
			{
				Array.Resize(ref OutputPins, OutputPins.Length + 1);
				OutputPins[^1] = pin;
			}
			// A root port has its own address. Preserve the child and pin
			// lookups for subsequent wire edits, including this same batch.
			if(pinMap!=null && !pinMap.TryAdd((pin.ID,0),pin))
			{
				// Ambiguous legacy address. Keep the original lookup order.
				pinMap=null;
				childMap=null;
			}
		}

		static SimPin CreateSimPinFromDescription(PinDescription desc, bool isInput, SimChip parent) => new(desc.ID, isInput, parent, (int)desc.BitCount);

		internal void RebindPorts(ChipDescription layout, SimChip parent)
		{
			IndexView();
			SimPin Bind(PinDescription desc, bool input)
			{
				var pin = IndexedPort(desc.ID);
				return pin != null && pin.isInput == input && pin.Width == (int)desc.BitCount
					? pin : CreateSimPinFromDescription(desc,input,this);
			}
			var inputs = layout.InputPins.Select(p => Bind(p,true)).ToArray();
			var outputs = layout.OutputPins.Select(p => Bind(p,false)).ToArray();
			void Index(SimPin[] pins, bool insert)
			{
				foreach (var pin in pins)
				{
					if (insert)
					{
						pinMap[(pin.ID,0)] = pin;
						if (parent?.pinMap != null) parent.pinMap[(ID,pin.ID)] = pin;
					}
					else
					{
						pinMap.Remove((pin.ID,0));
						parent?.pinMap?.Remove((ID,pin.ID));
					}
				}
			}
			Index(InputPins,false);
			Index(OutputPins,false);
			Index(InputPins=inputs,true);
			Index(OutputPins=outputs,true);
		}

		public void RemovePin(int removePinID)
		{
			InputPins = InputPins.Where(p => p.ID != removePinID).ToArray();
			OutputPins = OutputPins.Where(p => p.ID != removePinID).ToArray();
			if(IndexedPort(removePinID)!=null) pinMap.Remove((removePinID,0));
		}

		// StageEdits has already resolved a unique root pin. Only the
		// changed side needs a copy, even when a port changes direction.
		internal int RemovePort(SimPin pin)
		{
			ref var pins=ref (pin.isInput ? ref InputPins : ref OutputPins);
			int index=pins[^1]==pin ? pins.Length-1 : Array.IndexOf(pins,pin);
			var kept=new SimPin[pins.Length-1];
			if(index>0) Array.Copy(pins,kept,index);
			if(index<kept.Length) Array.Copy(pins,index+1,kept,index,kept.Length-index);
			pins=kept;
			pinMap.Remove((pin.ID,0));
			return index;
		}

		public void AddSubChip(SimChip subChip)
		{
			if(pinMap!=null)
			{
				childMap.Add(subChip.ID,subChip);
				foreach(var p in subChip.InputPins) pinMap[(subChip.ID,p.ID)]=p;
				foreach(var p in subChip.OutputPins) pinMap[(subChip.ID,p.ID)]=p;
			}
			subChip.Parent=this;
			subChip.CreationIndex = nextIndex++;
			if (batchChildren)
			{
				(appended ??= new List<SimChip>()).Add(subChip);
				return;
			}
			Array.Resize(ref SubChips, SubChips.Length + 1);
			SubChips[^1] = subChip;
#if SIM_TEST || UNITY_EDITOR
			ChildPublications++;
			PublishedChildSlots+=SubChips.Length;
#endif
		}

		public void AddConnection(PinAddress sourcePinAddress, PinAddress targetPinAddress)
		{
			try
			{
				ConnectPins(GetSimPinFromAddress(sourcePinAddress),GetSimPinFromAddress(targetPinAddress));
			}
			catch (Exception) when (EditTransaction.Current==null)
			{
				// Can fail to find pin if player has edited an existing chip to remove the pin, and then a chip is opened which uses the old version of that modified chip.
				// In that case we just ignore the failure and no connection is made.
			}
		}

		internal void ConnectPins(SimPin sourcePin,SimPin targetPin)
		{
			var targetChip=targetPin.parentChip;
			EditTransaction.Current?.Save(sourcePin);
			EditTransaction.Current?.Save(targetPin);
			if(targetChip!=this) EditTransaction.Current?.Save(targetChip);
			sourcePin.EditEdge(sourcePin.ConnectedTargetPins.Length,true);
			Array.Resize(ref sourcePin.ConnectedTargetPins, sourcePin.ConnectedTargetPins.Length + 1);
			sourcePin.ConnectedTargetPins[^1] = targetPin;
			targetPin.Detach();
			targetPin.AddSource(sourcePin);
			targetPin.numInputConnections++;
			if(targetPin.numInputConnections==1 && targetChip!=this) targetChip.numConnectedInputs++;
		}

		public void RemoveConnection(PinAddress sourcePinAddress, PinAddress targetPinAddress) =>
			DisconnectPins(GetSimPinFromAddress(sourcePinAddress),GetSimPinFromAddress(targetPinAddress));

		internal void DisconnectPins(SimPin sourcePin,SimPin removeTargetPin)
		{
			var targetChip=removeTargetPin.parentChip==this ? null : removeTargetPin.parentChip;

			// Remove first matching connection
			for (int i = 0; i < sourcePin.ConnectedTargetPins.Length; i++)
			{
				if (sourcePin.ConnectedTargetPins[i] == removeTargetPin)
				{
					EditTransaction.Current?.Save(sourcePin);
					EditTransaction.Current?.Save(removeTargetPin);
					if(targetChip!=null) EditTransaction.Current?.Save(targetChip);
					sourcePin.EditEdge(i,false);
					SimPin[] newArray = new SimPin[sourcePin.ConnectedTargetPins.Length - 1];
					Array.Copy(sourcePin.ConnectedTargetPins, 0, newArray, 0, i);
					Array.Copy(sourcePin.ConnectedTargetPins, i + 1, newArray, i, sourcePin.ConnectedTargetPins.Length - i - 1);
					sourcePin.ConnectedTargetPins = newArray;

					removeTargetPin.Detach();
					removeTargetPin.RemoveSource(sourcePin);
					removeTargetPin.numInputConnections -= 1;
					if (removeTargetPin.numInputConnections == 0)
					{
						PinState.SetAllDisconnected(ref removeTargetPin.State);
						removeTargetPin.latestSourceID = -1;
						removeTargetPin.latestSourceParentChipID = -1;
						if (targetChip != null) removeTargetPin.parentChip.numConnectedInputs--;
					}

					break;
				}
			}
		}
	}
}
