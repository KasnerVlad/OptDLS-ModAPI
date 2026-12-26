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
		// A parent occurs once in the invalidation walk, but every child ID
		// matters when projecting a change onto concrete instances.
		readonly Dictionary<string, Dictionary<ChipDescription, int[]>> placements = new(ChipDescription.NameComparer);
		readonly Dictionary<ChipDescription, string[]> indexedNames = new();
		readonly Dictionary<ChipDescription, int> positions = new();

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
			for (int i=0;i<allChips.Count;i++)
			{
				var desc=allChips[i];
				descriptionFromNameLookup.Add(desc.Name, desc);
				IndexParent(desc,i);
			}

			foreach (ChipDescription desc in hiddenChips)
			{
				descriptionFromNameLookup.Add(desc.Name, desc);
			}
		}

		void IndexParent(ChipDescription desc,int position)
		{
			positions[desc]=position;
			if (desc.SubChips == null || desc.SubChips.Length==0) return;
			var names=new List<string>();
			foreach (var group in desc.SubChips.GroupBy(s=>s.Name,ChipDescription.NameComparer))
			{
				if (group.Key==null) continue;
				if (!placements.TryGetValue(group.Key,out var parents))
					placements.Add(group.Key,parents=new Dictionary<ChipDescription,int[]>());
				parents.Add(desc,group.Select(s=>s.ID).ToArray());
				names.Add(group.Key);
			}
			indexedNames[desc]=names.ToArray();
		}

		void UnindexParent(ChipDescription desc)
		{
			positions.Remove(desc);
			// The editor may already have modified desc.SubChips in place.
			if (!indexedNames.Remove(desc,out var names)) return;
			foreach (var name in names)
			{
				var parents=placements[name];
				parents.Remove(desc);
				if (parents.Count==0) placements.Remove(name);
			}
		}

		public bool IsBuiltinChip(string name) => builtinChipNames.Contains(name);

		public bool HasChip(string name) => TryGetChipDescription(name, out _);

		public ChipDescription GetChipDescription(string name) => descriptionFromNameLookup[name];

		public bool TryGetChipDescription(string name, out ChipDescription description) => descriptionFromNameLookup.TryGetValue(name, out description);

		public void RemoveChip(string chipName)
		{
			Compiler.Invalidate(chipName);
			if (!TryGetChipDescription(chipName,out var old) || !positions.TryGetValue(old,out int index)) return;
			UnindexParent(old);
			descriptionFromNameLookup.Remove(chipName);
			allChips.RemoveAt(index);
			for (int i=index;i<allChips.Count;i++) positions[allChips[i]]=i;
			Version++;
		}

		// Invalidate once while reverse links still lead to every ancestor.
		// Only placements of the removed child changed. Reuse all other ID
		// arrays even when a parent contains thousands of those instances.
		internal void PublishDeletion(string name,ChipDescription[] parents)
		{
			RemoveChip(name);
			foreach(var parent in parents)
			{
				var old=descriptionFromNameLookup[parent.Name];
				int position=positions[old];
				positions.Remove(old);
				positions.Add(parent,position);
				allChips[position]=parent;
				descriptionFromNameLookup[parent.Name]=parent;
				var names=indexedNames[old];
				indexedNames.Remove(old);
				var retained=new string[names.Length-1];
				int count=0;
				foreach(string key in names)
				{
					if(ChipDescription.NameMatch(key,name)) continue;
					var group=placements[key];
					var ids=group[old];
					group.Remove(old);
					group.Add(parent,ids);
					retained[count++]=key;
				}
				if(count>0) indexedNames.Add(parent,retained);
			}
			placements.Remove(name);
		}

		public void NotifyChipSaved(ChipDescription description)
		{
			Compiler.Invalidate(description.Name);
			Store(description,description.Name);
		}

		public void NotifyChipRenamed(ChipDescription description, string nameOld)
		{
			Compiler.Invalidate(nameOld);
			Compiler.Invalidate(description.Name);
			Store(description,nameOld);
		}

		void Store(ChipDescription description,string previousName)
		{
			if (!ChipDescription.NameMatch(description.Name,previousName) && HasChip(description.Name))
				throw new System.ArgumentException("Duplicate chip name",nameof(description));
			int index=allChips.Count;
			if (TryGetChipDescription(previousName,out var old))
			{
				index=positions[old];
				UnindexParent(old);
				descriptionFromNameLookup.Remove(previousName);
				allChips[index]=description;
			}
			else AddChipToLibrary(description);
			descriptionFromNameLookup.Add(description.Name,description);
			IndexParent(description,index);
			Version++;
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
			return chipName!=null && placements.TryGetValue(chipName,out var parents)
				? parents.Keys.OrderBy(p=>positions[p]).ToArray() : System.Array.Empty<ChipDescription>();
		}

		internal IReadOnlyList<int> GetChildIds(ChipDescription parent,string name) =>
			placements.TryGetValue(name,out var parents) && parents.TryGetValue(parent,out var ids)
				? ids : System.Array.Empty<int>();

		void AddChipToLibrary(ChipDescription description, bool hidden = false)
		{
			if (hidden) hiddenChips.Add(description);
			else allChips.Add(description);
		}
	}
}
