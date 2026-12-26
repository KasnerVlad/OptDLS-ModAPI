using System;
using System.Collections.Generic;
using System.Linq;
using DLS.Description;
using DLS.SaveSystem;
using UnityEngine;

namespace DLS.Game
{
	public class UndoController
	{
		readonly List<UndoAction> undoHistory = new();
		int undoIndex = -1;
		readonly DevChipInstance devChip;

		public UndoController(DevChipInstance devChip)
		{
			this.devChip = devChip;
		}

		public void Clear()
		{
			undoHistory.Clear();
			undoIndex = -1;
		}

		public void TryUndo()
		{
			if (undoIndex == -1) return;

			UndoAction action = undoHistory[undoIndex];
			undoIndex--;

			UndoRedo(action, true);
		}

		public void TryRedo()
		{
			if (undoIndex == undoHistory.Count - 1) return;

			UndoAction action = undoHistory[undoIndex + 1];
			undoIndex++;

			UndoRedo(action, false);
		}

		public void RecordAddWire(WireInstance wire) => RecordAddOrDeleteWire(wire, false);

		public void RecordDeleteWire(WireInstance wire) => RecordAddOrDeleteWire(wire, true);

		void RecordAddOrDeleteWire(WireInstance wire, bool delete)
		{
			DescriptionCreator.UpdateWireIndicesForDescriptionCreation(devChip);
			int wireIndex = wire.descriptionCreator_wireIndex;
			WireDescription wireDesc = DescriptionCreator.CreateWireDescription(wire);

			FullWireState stateBeforeDelete = null;
			if (delete) stateBeforeDelete = CreateFullWireState(devChip, new HashSet<WireInstance>(new[] { wire }));

			WireExistenceAction action = new()
			{
				wireDescription = wireDesc,
				wireIndex = wireIndex,
				fullWireStateBeforeDelete = stateBeforeDelete,
				isDeleteAction = delete
			};

			RecordUndoAction(action);
		}


		public void RecordMoveElements(List<IMoveable> movedElements)
		{
			int count = movedElements.Count;
			MoveUndoAction moveUndoAction = new()
			{
				subChipIDs = new int[count],
				originalPositions = new Vector2[count],
				newPositions = new Vector2[count]
			};

			// Selected elements
			for (int i = 0; i < count; i++)
			{
				IMoveable element = movedElements[i];
				moveUndoAction.subChipIDs[i] = element.ID;
				moveUndoAction.originalPositions[i] = element.MoveStartPosition;
				moveUndoAction.newPositions[i] = element.Position;
			}

			// Wire move offsets
			int wireCount = devChip.Wires.Count;
			moveUndoAction.wireMoveOffsets = new Vector2[wireCount];
			for (int i = 0; i < wireCount; i++)
			{
				moveUndoAction.wireMoveOffsets[i] = devChip.Wires[i].MoveOffset;
			}

			RecordUndoAction(moveUndoAction);
		}

		public void RecordDeleteElements(List<IMoveable> deletedElements)
		{
			bool hasConnectedWires = true; // Todo: test if true so don't backup wire state unnecessarily
			RecordAddOrDeleteElements(deletedElements, true, hasConnectedWires);
		}

		public void RecordAddElements(List<IMoveable> addedElements, bool hasWires)
		{
			RecordAddOrDeleteElements(addedElements, false, hasWires);
		}

		// A bus is a pair of elements. Its two ends must be edited together.
		public bool ReplaceSubChip(SubChipInstance original, SubChipInstance replacement)
		{
			if (original == null || replacement == null || original.ID != replacement.ID ||
			    original.IsBus != replacement.IsBus || !devChip.Elements.Contains(original) ||
			    !devChip.CanAddSubchip(replacement.Description.Name)) return false;

			if (original.IsBus)
			{
				// The origin selects the width of both ends. Preserve the other
				// end's ID, position, label and flip even on a width change.
				if (!ChipTypeHelper.IsBusOriginType(original.ChipType) ||
				    !ChipTypeHelper.IsBusOriginType(replacement.ChipType) ||
				    !devChip.TryGetSubChipByID(original.LinkedBusPairID, out var end) ||
				    end.ChipType != ChipTypeHelper.GetCorrespondingBusTerminusType(original.ChipType) ||
				    end.LinkedBusPairID != original.ID) return false;
				var type = ChipTypeHelper.GetCorrespondingBusTerminusType(replacement.ChipType);
				var name = ChipTypeHelper.GetName(type);
				if (!Project.ActiveProject.chipLibrary.TryGetChipDescription(name, out var definition)) return false;
				var desc = DescriptionCreator.CreateSubChipDescription(end);
				desc.Name = name;
				var terminus = new SubChipInstance(definition,desc);
				replacement.SetLinkedBusPair(terminus);
				terminus.SetLinkedBusPair(replacement);
				Project.ActiveProject.controller.CancelEverything();
				var pair = new BusAction(devChip,original,end,replacement,terminus);
				pair.Trigger(false,devChip);
				RecordUndoAction(pair);
				return true;
			}

			var action = new ReplaceAction
			{
				before = DescriptionCreator.CreateSubChipDescription(original),
				after = DescriptionCreator.CreateSubChipDescription(replacement)
			};
			Project.ActiveProject.controller.CancelEverything();
			action.Apply(devChip, original, replacement, false);
			RecordUndoAction(action);
			return true;
		}

		void RecordAddOrDeleteElements(List<IMoveable> elements, bool delete, bool hasWires)
		{
			List<SubChipInstance> subchips = elements.OfType<SubChipInstance>().ToList();
			DevPinInstance[] devPins = elements.OfType<DevPinInstance>().ToArray();

			// When deleting elements, store full state of ALL wires, not just those affected by the deletion.
			// This is because other wires may be connected to the deleted wires (in which case their points are modified),
			// and we want their original state to be restored as well. It's a bit of a pain to specially handle those, so just do a full state backup.
			// Note: also store wire state when duplicating elements, as any connected wires are duplicated and placed along with them.
			FullWireState wireState = null;
			if (hasWires)
			{
				HashSet<WireInstance> wiresThatWillBeDeletedAutomatically = new();
				foreach (IMoveable element in elements)
				{
					devChip.GetWiresAttachedToElement(element.ID, wiresThatWillBeDeletedAutomatically);
				}

				wireState = CreateFullWireState(devChip, wiresThatWillBeDeletedAutomatically);
			}

			ElementExistenceAction deleteAction = new()
			{
				chipNames = subchips.Select(s => s.Description.Name).ToArray(),
				subchipDescriptions = subchips.Select(DescriptionCreator.CreateSubChipDescription).ToArray(),
				pinDescriptions = devPins.Select(DescriptionCreator.CreatePinDescription).ToArray(),
				pinInInputFlags = devPins.Select(p => p.IsInputPin).ToArray(),
				wireStateBeforeDelete = wireState,
				isDeleteAction = delete
			};

			RecordUndoAction(deleteAction);
		}

		static FullWireState CreateFullWireState(DevChipInstance devChip, HashSet<WireInstance> wiresThatWillBeDeleted)
		{
			DescriptionCreator.UpdateWireIndicesForDescriptionCreation(devChip);
			WireDescription[] wireDescriptions = new WireDescription[devChip.Wires.Count];
			bool[] willDeleteWireFlags = new bool[devChip.Wires.Count];

			for (int i = 0; i < wireDescriptions.Length; i++)
			{
				wireDescriptions[i] = DescriptionCreator.CreateWireDescription(devChip.Wires[i]);
				willDeleteWireFlags[i] = wiresThatWillBeDeleted.Contains(devChip.Wires[i]);
				//Debug.Log($"Full wire state: {i}  Will delete: {willDeleteWireFlags[i]}");
			}

			FullWireState wireStateBeforeDelete = new()
			{
				wireDescriptions = wireDescriptions,
				createFlags = willDeleteWireFlags,
			};

			return wireStateBeforeDelete;
		}

		void RecordUndoAction(UndoAction action)
		{
			if (undoIndex != undoHistory.Count)
			{
				undoHistory.RemoveRange(undoIndex + 1, undoHistory.Count - (undoIndex + 1));
			}

			undoHistory.Add(action);
			undoIndex = undoHistory.Count - 1;
		}

		void UndoRedo(UndoAction action, bool undo)
		{
			Project.ActiveProject.controller.CancelEverything();

			try
			{
				if (action is MoveUndoAction move)
				{
					move.Trigger(undo, devChip);
				}
				else if (action is BusAction bus)
				{
					bus.Trigger(undo, devChip);
				}
				else if (action is ReplaceAction replace)
				{
					replace.Trigger(undo, devChip);
				}
				else if (action is ElementExistenceAction elementExistence)
				{
					elementExistence.Trigger(undo, devChip);
				}
				else if (action is WireExistenceAction wireExistence)
				{
					wireExistence.Trigger(undo, devChip);
				}
			}
			catch (Exception e)
			{
				if (Application.isEditor) Debug.Log($"Undo/redo action failed. Reason: {e.Message} Stack trace: {e.StackTrace}");
			}
		}


		class MoveUndoAction : UndoAction
		{
			public int[] subChipIDs;
			public Vector2[] originalPositions;
			public Vector2[] newPositions;
			public Vector2[] wireMoveOffsets;


			public void Trigger(bool undo, DevChipInstance devChip)
			{
				Dictionary<int, IMoveable> elementLookupByID = devChip.Elements.ToDictionary(element => element.ID, element => element);
				for (int i = 0; i < subChipIDs.Length; i++)
				{
					IMoveable element = elementLookupByID[subChipIDs[i]];
					element.Position = undo ? originalPositions[i] : newPositions[i];
					Project.ActiveProject.controller.Select(element, true);
				}

				for (int i = 0; i < devChip.Wires.Count; i++)
				{
					devChip.Wires[i].MoveOffset = wireMoveOffsets[i] * (undo ? -1 : 1);
					devChip.Wires[i].ApplyMoveOffset();
				}
			}
		}

		class WireExistenceAction : UndoAction
		{
			public WireDescription wireDescription;
			public int wireIndex;
			public bool isDeleteAction;
			public FullWireState fullWireStateBeforeDelete;


			public void Trigger(bool undo, DevChipInstance devChip)
			{
				if (!isDeleteAction) undo = !undo;
				bool addWire = undo;

				if (addWire)
				{
					if (fullWireStateBeforeDelete != null)
					{
						fullWireStateBeforeDelete.Restore(devChip);
					}
					else
					{
						(WireInstance loadedWire, bool failed) = DevChipInstance.TryLoadWireFromDescription(wireDescription, wireIndex, devChip, devChip.Wires);
						if (failed) throw new Exception("Failed to load wire in undo/redo action");
						else devChip.AddWire(loadedWire, false, wireIndex);
					}
				}
				else
				{
					devChip.DeleteWire(devChip.Wires[wireIndex]);
				}
			}
		}

		class FullWireState
		{
			public WireDescription[] wireDescriptions;
			public bool[] createFlags;

			public void Restore(DevChipInstance devChip)
			{
				for (int i = 0; i < wireDescriptions.Length; i++)
				{
					//Debug.Log($"Restoring wire {i} | Create new = {createFlags[i]}");
					(WireInstance loadedWire, bool failed) res = DevChipInstance.TryLoadWireFromDescription(wireDescriptions[i], i, devChip, devChip.Wires);
					if (res.failed) throw new Exception("Failed to load wire in undo/redo action");

					if (createFlags[i]) devChip.AddWire(res.loadedWire, false, i);
					else devChip.Wires[i] = res.loadedWire;
				}
			}
		}

		sealed class BusAction : UndoAction
		{
			readonly SubChipDescription[] before, after;
			readonly FullWireState wires;
			readonly WireDescription[] lines;

			internal BusAction(DevChipInstance dev, SubChipInstance origin, SubChipInstance end,
				SubChipInstance replacement, SubChipInstance terminus)
			{
				before = new[] { DescriptionCreator.CreateSubChipDescription(origin), DescriptionCreator.CreateSubChipDescription(end) };
				after = new[] { DescriptionCreator.CreateSubChipDescription(replacement), DescriptionCreator.CreateSubChipDescription(terminus) };
				var attached = new HashSet<WireInstance>();
				dev.GetWiresAttachedToElement(origin.ID,attached);
				dev.GetWiresAttachedToElement(end.ID,attached);
				wires = CreateFullWireState(dev,attached);
				if (origin.ChipType == replacement.ChipType) return;
				// Changing width invalidates every external branch. The bus
				// line itself is a connection between two matching new pins.
				lines = dev.Wires.Where(w => attached.Contains(w) && w.IsBusWire).Select(w =>
				{
					var line = DescriptionCreator.CreateWireDescription(w);
					line.SourcePinAddress = replacement.OutputPins[0].Address;
					line.TargetPinAddress = terminus.InputPins[0].Address;
					return line;
				}).ToArray();
			}

			internal void Trigger(bool undo, DevChipInstance dev)
			{
				var target = undo ? before : after;
				var pair = target.Select(d => new SubChipInstance(Project.ActiveProject.chipLibrary.GetChipDescription(d.Name),d)).ToArray();
				var current = target.Select(d => dev.GetSubchips().Single(c => c.ID==d.ID)).ToArray();
				// Delete branches before their line to avoid cascading removal
				// while enumerating the same wire list.
				var attached = new HashSet<WireInstance>();
				foreach (var chip in current) dev.GetWiresAttachedToElement(chip.ID,attached);
				foreach (var wire in attached.OrderBy(w => w.IsBusWire)) dev.DeleteWire(wire);
				foreach (var chip in current) dev.DeleteSubChip(chip);
				foreach (var chip in pair) dev.AddNewSubChip(chip,false);
				if (undo || lines == null) wires.Restore(dev);
				else foreach (var line in lines)
					dev.AddWire(new WireInstance(new WireInstance.ConnectionInfo { pin=pair[0].OutputPins[0] },
						new WireInstance.ConnectionInfo { pin=pair[1].InputPins[0] },line.Points,dev.Wires.Count),false);
			}
		}

		class ReplaceAction : UndoAction
		{
			public SubChipDescription before, after;
			FullWireState removed;

			public void Trigger(bool undo, DevChipInstance devChip)
			{
				var target = undo ? before : after;
				var definition = Project.ActiveProject.chipLibrary.GetChipDescription(target.Name);
				var current = devChip.GetSubchips().Single(c => c.ID == target.ID);
				Apply(devChip, current, new SubChipInstance(definition, target), undo);
			}

			public void Apply(DevChipInstance devChip, SubChipInstance old, SubChipInstance replacement, bool undo)
			{
				var attached = new List<(WireInstance wire, PinInstance source, PinInstance target)>();
				var incompatible = new HashSet<WireInstance>();
				var ports = replacement.AllPins.ToDictionary(p => (p.IsSourcePin, p.Address.PinID, p.bitCount));
				PinInstance Map(PinInstance pin) => pin.parent != old ? pin :
					ports.GetValueOrDefault((pin.IsSourcePin, pin.Address.PinID, pin.bitCount));
				foreach (var wire in devChip.Wires)
				{
					if (wire.SourcePin.parent != old && wire.TargetPin.parent != old) continue;
					var source = Map(wire.SourcePin);
					var target = Map(wire.TargetPin);
					attached.Add((wire, source, target));
					if (source == null || target == null) incompatible.Add(wire);
				}
				// Deleting a wire can change the geometry of dependent branches.
				if (!undo && incompatible.Count != 0) removed = CreateFullWireState(devChip, incompatible);
				devChip.ReplaceChild(old, replacement, attached, incompatible);
				if (undo) removed?.Restore(devChip);
			}
		}

		class ElementExistenceAction : UndoAction
		{
			public string[] chipNames;
			public SubChipDescription[] subchipDescriptions;

			public PinDescription[] pinDescriptions;
			public bool[] pinInInputFlags;
			public FullWireState wireStateBeforeDelete;

			public bool isDeleteAction;

			public void Trigger(bool undo, DevChipInstance devChip)
			{
				if (!isDeleteAction) undo = !undo;
				bool addElement = undo;


				// ---- Handle subchips ----
				for (int i = 0; i < chipNames.Length; i++)
				{
					ChipDescription description = Project.ActiveProject.chipLibrary.GetChipDescription(chipNames[i]);

					if (addElement)
					{
						SubChipInstance subchip = new(description, subchipDescriptions[i]);
						devChip.AddNewSubChip(subchip, false);
						Project.ActiveProject.controller.Select(subchip, true);
					}
					else if (!devChip.TryDeleteSubChipByID(subchipDescriptions[i].ID))
					{
						// (bus pairs deleted automatically, so the other part is expected to fail)
						if (!ChipTypeHelper.IsBusType(description.ChipType)) throw new Exception("Failed to delete subchip");
					}
				}

				// ---- Handle dev pins ----
				for (int i = 0; i < pinDescriptions.Length; i++)
				{
					PinDescription pinDescription = pinDescriptions[i];

					if (addElement)
					{
						DevPinInstance devPin = new(pinDescription, pinInInputFlags[i]);
						devChip.AddNewDevPin(devPin, false);
						Project.ActiveProject.controller.Select(devPin, true);
					}
					else
					{
						if (!devChip.TryDeleteDevPinByID(pinDescription.ID)) throw new Exception("Failed to delete dev pin");
					}
				}

				if (addElement && wireStateBeforeDelete != null)
				{
					wireStateBeforeDelete.Restore(devChip);
				}
			}
		}

		class UndoAction
		{
		}
	}
}
