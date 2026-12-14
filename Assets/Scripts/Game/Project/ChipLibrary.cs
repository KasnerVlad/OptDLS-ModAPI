using System.Collections.Generic;
using System.Linq;
using DLS.Description;
using DLS.Simulation;

namespace DLS.Game
{
	public class ChipLibrary
	{
		internal DefinitionCompiler Compiler { get; private set; }
		internal string CacheDirectory;
		internal long Version { get; private set; }
		readonly Dictionary<ChipType,LogicExtension> extensions=new();

		// Install before starting the project. The numeric type is provided by
		// the extension, never inferred from a chip name or its wiring.
		[UnityEngine.Scripting.Preserve]
		public void RegisterLogic(ChipType type, LogicExtension extension)
		{
			if (System.Enum.IsDefined(typeof(ChipType),type)) throw new System.ArgumentException("Reserved chip type");
			extensions[type]=extension ?? throw new System.ArgumentNullException(nameof(extension));
			Version++;
			InvalidatePlans();
		}
		internal LogicExtension Extension(ChipType type) => extensions.TryGetValue(type,out var e) ? e : null;

		// Copy only the reachable definitions. Never enumerate the live lookup on
		// the simulation thread while the editor is replacing or deleting entries.
		internal ChipLibrary Snapshot(ChipDescription root)
		{
			var seen = new HashSet<string>(ChipDescription.NameComparer);
			var custom = new List<ChipDescription>();
			var builtin = new List<ChipDescription>();
			void Visit(ChipDescription d)
			{
				if (!seen.Add(d.Name)) return;
				var subs = (SubChipDescription[])d.SubChips.Clone();
				for (int i=0;i<subs.Length;i++)
				{
					subs[i].InternalData = (uint[])subs[i].InternalData?.Clone();
					subs[i].OutputPinColourInfo = (OutputPinColourInfo[])subs[i].OutputPinColourInfo?.Clone();
					Visit(GetChipDescription(subs[i].Name));
				}
				var wires = (WireDescription[])d.Wires.Clone();
				for (int i=0;i<wires.Length;i++) wires[i].Points = (UnityEngine.Vector2[])wires[i].Points?.Clone();
				var copy = new ChipDescription
				{
					Name=d.Name, DLSVersion=d.DLSVersion, NameLocation=d.NameLocation, Size=d.Size, Colour=d.Colour,
					ChipType=d.ChipType, SubChips=subs, Wires=wires, Displays=(DisplayDescription[])d.Displays?.Clone(),
					InputPins=(PinDescription[])d.InputPins.Clone(), OutputPins=(PinDescription[])d.OutputPins.Clone()
				};
				(IsBuiltinChip(d.Name) ? builtin : custom).Add(copy);
			}
			Visit(root);
			var copy = new ChipLibrary(custom.ToArray(), builtin.ToArray()) { CacheDirectory = CacheDirectory };
			foreach(var item in extensions) copy.extensions.Add(item.Key,item.Value);
			copy.InvalidatePlans();
			return copy;
		}

		internal void InvalidatePlans() => Compiler = new DefinitionCompiler(this, CacheDirectory);
		public readonly List<ChipDescription> allChips = new();

		readonly HashSet<string> builtinChipNames = new(ChipDescription.NameComparer);
		readonly Dictionary<string, ChipDescription> descriptionFromNameLookup = new(ChipDescription.NameComparer);

		readonly List<ChipDescription> hiddenChips = new();

		public ChipLibrary(ChipDescription[] customChips, ChipDescription[] builtinChips)
		{
			// Add built-in chips to list of all chips
			foreach (ChipDescription chip in builtinChips)
			{
				// Bus terminus chip should not be shown to the user (it is created automatically upon placement of a bus start point)
				bool hidden = ChipTypeHelper.IsBusTerminusType(chip.ChipType);

				AddChipToLibrary(chip, hidden);
				builtinChipNames.Add(chip.Name);
			}

			// Add custom chips to list of all chips
			foreach (ChipDescription chip in customChips)
			{
				AddChipToLibrary(chip);
			}

			RebuildChipDescriptionLookup();
		}

		void RebuildChipDescriptionLookup()
		{
			if (Compiler == null) InvalidatePlans();
			Version++;
			descriptionFromNameLookup.Clear();
			foreach (ChipDescription desc in allChips)
			{
				descriptionFromNameLookup.Add(desc.Name, desc);
			}

			foreach (ChipDescription desc in hiddenChips)
			{
				descriptionFromNameLookup.Add(desc.Name, desc);
			}
		}


		public bool IsBuiltinChip(string name) => builtinChipNames.Contains(name);

		public bool HasChip(string name) => TryGetChipDescription(name, out _);

		public ChipDescription GetChipDescription(string name) => descriptionFromNameLookup[name];

		public bool TryGetChipDescription(string name, out ChipDescription description) => descriptionFromNameLookup.TryGetValue(name, out description);

		public void RemoveChip(string chipName)
		{
			Compiler.Invalidate(chipName);
			allChips.RemoveAll(c => c.NameMatch(chipName));
			RebuildChipDescriptionLookup();
		}

		public void NotifyChipSaved(ChipDescription description)
		{
			Compiler.Invalidate(description.Name);
			// Replace chip description if already exists
			bool foundChip = false;

			for (int i = 0; i < allChips.Count; i++)
			{
				if (allChips[i].NameMatch(description.Name))
				{
					allChips[i] = description;
					foundChip = true;
					break;
				}
			}

			// Otherwise add as new description
			if (!foundChip) AddChipToLibrary(description);

			RebuildChipDescriptionLookup();
		}

		public void NotifyChipRenamed(ChipDescription description, string nameOld)
		{
			Compiler.Invalidate(nameOld);
			Compiler.Invalidate(description.Name);
			// Replace chip description
			for (int i = 0; i < allChips.Count; i++)
			{
				if (allChips[i].NameMatch(nameOld))
				{
					allChips[i] = description;
					break;
				}
			}

			RebuildChipDescriptionLookup();
		}

		public string[] GetAllCustomChipNames()
		{
			List<string> customChipNames = new();

			foreach (ChipDescription chip in allChips)
			{
				if (!IsBuiltinChip(chip.Name))
				{
					customChipNames.Add(chip.Name);
				}
			}

			return customChipNames.ToArray();
		}

		// Returns the descriptions of all chips that use the given chip as a direct subchip
		public ChipDescription[] GetDirectParentChips(string chipName)
		{
			List<ChipDescription> parents = new();

			foreach (ChipDescription other in allChips)
			{
				if (other.SubChips == null) continue;
				if (other.SubChips.Any(subchip => ChipDescription.NameMatch(subchip.Name, chipName)))
				{
					parents.Add(other);
				}
			}

			return parents.ToArray();
		}

		void AddChipToLibrary(ChipDescription description, bool hidden = false)
		{
			if (hidden) hiddenChips.Add(description);
			else allChips.Add(description);
		}
	}
}
