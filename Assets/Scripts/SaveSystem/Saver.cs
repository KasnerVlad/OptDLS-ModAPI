using System;
using System.IO;
using System.Collections.Generic;
using DLS.Description;
using DLS.Game;

namespace DLS.SaveSystem
{
	public static class Saver
	{
		public static void SaveAppSettings(AppSettings settings)
		{
			string data = Serializer.SerializeAppSettings(settings);
			WriteToFile(data, SavePaths.AppSettingsPath);
		}

		public static void SaveProjectDescription(ProjectDescription projectDescription)
		{
			projectDescription.LastSaveTime = DateTime.Now;
			projectDescription.DLSVersion_LastSaved = Main.DLSVersion.ToString();
			projectDescription.DLSVersion_EarliestCompatible = Main.DLSVersion_EarliestCompatible.ToString();

			string data = Serializer.SerializeProjectDescription(projectDescription);
			WriteToFile(data, SavePaths.GetProjectDescriptionPath(projectDescription.ProjectName));
		}

		// Stage next to each destination so publication only needs same-volume
		// replacements. Until Commit the project and all originals are intact.
		internal sealed class ChipDeletion : IDisposable
		{
			readonly List<(string path,string staged,string backup)> files=new();
			readonly string source,deleted;
			internal readonly ChipDescription[] Parents;
			internal readonly ProjectDescription Settings;
			bool committed;
#if SIM_TEST || UNITY_EDITOR
			internal long JsonBytes;
#endif

			internal ChipDeletion(string directory,string name,ChipDescription[] parents,ProjectDescription settings)
			{
				string ChipPath(string chip)
				{
					if(string.IsNullOrWhiteSpace(chip) || chip!=Path.GetFileName(chip))
						throw new InvalidDataException("Invalid chip filename");
					return Path.Combine(directory,"Chips",chip+".json");
				}
				source=ChipPath(name);
				deleted=Path.Combine(directory,"Deleted Chips",name+".json");
				Settings=settings;
				Parents=new ChipDescription[parents.Length];
				try
				{
					for(int i=0;i<parents.Length;i++)
					{
						var updated=DescriptionCreator.WithoutChild(parents[i],name);
						Stage(ChipPath(updated.Name),Serializer.SerializeChipDescription(updated));
						Parents[i]=updated;
					}
					Stage(Path.Combine(directory,SavePaths.ProjectFileName),Serializer.SerializeProjectDescription(settings));
				}
				catch { Dispose(); throw; }
			}

			void Stage(string path,string contents)
			{
				string temp=Path.Combine(Path.GetDirectoryName(path),Guid.NewGuid().ToString("N")+".tmp");
				using var output=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None);
				files.Add((path,temp,temp+".bak"));
				using var writer=new StreamWriter(output);
				writer.Write(contents);
#if SIM_TEST || UNITY_EDITOR
				writer.Flush();
				JsonBytes+=output.Position;
#endif
			}

			internal void Commit()
			{
				Directory.CreateDirectory(Path.GetDirectoryName(deleted));
				string destination=SaveUtils.EnsureUniqueFileName(deleted);
				int done=0;
				try
				{
					foreach(var file in files)
					{
						File.Replace(file.staged,file.path,file.backup);
						done++;
					}
					File.Move(source,destination);
					committed=true;
				}
				catch(Exception failure)
				{
					// Keep the backup of any file that could not be restored.
					var errors=new List<Exception>{failure};
					while(done>0)
					{
						var file=files[--done];
						try { File.Replace(file.backup,file.path,null); }
						catch(Exception e) { errors.Add(e); }
					}
					if(errors.Count>1) throw new AggregateException(errors);
					throw;
				}
			}

			public void Dispose()
			{
				foreach(var file in files)
				{
					try { File.Delete(committed ? file.backup : file.staged); }
					catch(IOException) { }
					catch(UnauthorizedAccessException) { }
				}
			}
		}

		public static void RenameProject(string nameOld, string nameNew)
		{
			ProjectDescription desc = Loader.LoadProjectDescription(nameOld);
			desc.ProjectName = nameNew;
			Directory.Move(SavePaths.GetProjectPath(nameOld), SavePaths.GetProjectPath(nameNew));
			SaveProjectDescription(desc);
		}

		public static void DuplicateProject(string nameOriginal, string nameDuplicate)
		{
			SaveUtils.CopyDirectory(SavePaths.GetProjectPath(nameOriginal), SavePaths.GetProjectPath(nameDuplicate), true);
			ProjectDescription descNew = Loader.LoadProjectDescription(nameDuplicate);
			descNew.ProjectName = nameDuplicate;
			SaveProjectDescription(descNew);
		}

		public static void SaveChip(ChipDescription chipDescription, string projectName)
		{
			string serializedDescription = CreateSerializedChipDescription(chipDescription);
			WriteToFile(serializedDescription, GetChipFilePath(chipDescription.Name, projectName));
		}


		public static ChipDescription CloneChipDescription(ChipDescription desc)
		{
			if (desc == null) return null;
			return Serializer.DeserializeChipDescription(Serializer.SerializeChipDescription(desc));
		}


		public static string CreateSerializedChipDescription(ChipDescription chipDescription) => Serializer.SerializeChipDescription(chipDescription);


		// Delete chip save file, with option to keep backup in a DeletedChips folder.
		public static void DeleteChip(string chipName, string projectName, bool backupInDeletedFolder = true)
		{
			string filePath = GetChipFilePath(chipName, projectName);
			if (backupInDeletedFolder)
			{
				string deletedChipDirectoryPath = SavePaths.GetDeletedChipsPath(projectName);
				string deletedFilePath = SaveUtils.EnsureUniqueFileName(Path.Combine(deletedChipDirectoryPath, chipName + ".json"));
				SavePaths.EnsureDirectoryExists(Path.GetDirectoryName(deletedFilePath));
				File.Move(filePath, deletedFilePath);
			}
			else
			{
				File.Delete(filePath);
			}
		}

		public static void DeleteProject(string projectName, bool backupInDeletedFolder = true)
		{
			string projectPath = SavePaths.GetProjectPath(projectName);

			if (backupInDeletedFolder)
			{
				SavePaths.EnsureDirectoryExists(SavePaths.DeletedProjectsPath);
				string deletedPath = Path.Combine(SavePaths.DeletedProjectsPath, projectName);
				deletedPath = SaveUtils.EnsureUniqueDirectoryName(deletedPath);
				Directory.Move(projectPath, deletedPath);
			}
			//Directory.Move
		}

		public static bool HasUnsavedChanges(ChipDescription lastSaved, ChipDescription current)
		{
			string jsonA = CreateSerializedChipDescription(lastSaved);
			string jsonB = CreateSerializedChipDescription(current);
			return !UnsavedChangeDetector.IsEquivalentJson(jsonA, jsonB);
		}

		static void WriteToFile(string data, string path)
		{
			Directory.CreateDirectory(Path.GetDirectoryName(path));
			using StreamWriter writer = new(path);
			writer.Write(data);
		}

		static string GetChipFilePath(string chipName, string projectName)
		{
			string saveDirectoryPath = SavePaths.GetChipsPath(projectName);
			return Path.Combine(saveDirectoryPath, chipName + ".json");
		}
	}
}