"""Run the shipped assemblies in an isolated Unity host without SIM_TEST."""
from pathlib import Path
import hashlib
import shutil
import subprocess
import sys

here=Path(__file__).resolve().parent
repo=here.parents[2]
src=repo/'Assets/Scripts/Simulation'
managed=repo/'Builds/v1.4.5.7/OptDLS_Data/Managed'
out=here/'scratch'/sys.argv[1]
if out.parent.resolve()!=here/'scratch' or not out.name.isalnum(): raise ValueError(out)
out.mkdir()
shutil.copytree(repo/'Packages',out/'Packages')
shutil.copytree(repo/'ProjectSettings',out/'ProjectSettings')
assets=out/'Assets'
shutil.copytree(repo/'Assets/Scripts/Seb/SebVis/Internal/Resources/Fonts',assets/'Resources/Fonts')
(assets/'Editor').mkdir(parents=True)
for name in ['DLS','DLS.Description','DLS.Kernel','Assembly-Seb','SebVisDev']:
    shutil.copy2(managed/(name+'.dll'),assets)

def extract(file,a,b):
    code=(src/file).read_text(encoding='utf8')
    return code[code.index(a):code.index(b,code.index(a))]

# The stripped Player JSON assembly cannot bind to the editor class library.
shutil.copy2(repo/'Assets/Scripts/Description/Serialization/Newtonsoft/Runtime/Newtonsoft.Json.dll',assets)
code="""
using System;
using System.IO;
using System.Threading;
using System.Reflection;
using System.Collections.Generic;
using System.Linq;
using DLS.Game;
using DLS.Description;
using DLS.Simulation;
using UnityEngine;

public static class ReleasePath
{
    static ChipLibrary library;
""" + extract('Acceptance.cs','        sealed class Circuit','        static void LogicChecks') + extract(
    'SharedChecks145.cs','        sealed class SharedBoard','        // A command') + """
    public static void Run()
    {
        var builtin=BuiltinChipCreator.CreateAllBuiltinChipDescriptions();
        library=new ChipLibrary(Array.Empty<ChipDescription>(),builtin);
        const BindingFlags inner=BindingFlags.NonPublic | BindingFlags.Instance;
        const BindingFlags shared=BindingFlags.NonPublic | BindingFlags.Static;
        typeof(Seb.Vis.Draw).GetMethods(shared).Single(m=>m.Name.Contains("LoadDefaultFonts")).Invoke(null,null);
        foreach(var model in new[]{PropagationModel.SimpleDLS,PropagationModel.Snapshot})
        {
            var board=new SharedBoard(4096,1,false,false);
            var settings=new ProjectDescription{ProjectName=Path.GetFullPath("save-"+model),Propagation=model,
                Prefs_SimPaused=true,Prefs_SimStepsPerClockTick=7,DeterministicSeed=1457,StarredList=new(),ChipCollections=new()};
            var project=new Project(settings,board.lib){audioState=new AudioState()};
            var (dev,failed)=DevChipInstance.LoadFromDescriptionTest(board.host,board.lib);
            if(failed) throw new Exception("load");
            Simulator.Model=model;
            var root=Simulator.BuildSimChip(board.host,board.lib);
            dev.SetSimChip(root);
            object Call(string name,params object[] args)=>typeof(Project).GetMethod(name,inner).Invoke(project,args);
            IDisposable Frame()=>(IDisposable)Call("EnterFrame",false);
            Call("SetNewActiveDevChip",dev);
            typeof(Simulator).GetMethod("Prepare",shared).Invoke(null,new object[]{root,null,0});
            var plan=typeof(Simulator).GetField("Plan",shared).GetValue(null);
            var pins=dev.GetInputPins();
            pins[0].Pin.PlayerInputState=1;
            pins[1].Pin.PlayerInputState=0;
            try
            {
                project.StartSimulation();
                for(int i=0;i<7;i++)
                {
                    using(Frame())
                    {
                        if(i==3) Call("SaveLibraryChip",board.versions[1],true);
                        typeof(Project).GetField("publicationRequested",inner).SetValue(project,true);
                        project.advanceSingleSimStep=true;
                    }
                    for(int j=0;;j++)
                    {
                        Thread.Sleep(1);
                        using(Frame()) if(Simulator.simulationFrame==i+1 && !(bool)typeof(Project).GetField("publicationRequested",inner).GetValue(project)) break;
                        if(j>10000) throw new Exception("publication timeout "+i);
                    }
                    if(i==2 || i==6)
                    {
                        bool local=(bool)plan.GetType().GetField("sharedActive",inner).GetValue(plan);
                        bool expected=i==6 && !Environment.GetCommandLineArgs().Contains("-orderedDefinitions");
                        uint output=i==2 ? 0u : 1u;
                        if(local!=expected || root.OutputPins.Take(2).Any(p=>p.State!=output) ||
                            typeof(Simulator).GetField("Plan",shared).GetValue(null)!=plan) throw new Exception("path or output");
                        Debug.Log($"RELEASE_PATH {model} tick={Simulator.simulationFrame} local={local} output={output}");
                    }
                }
            }
            finally { project.NotifyExit(); }
        }
        Debug.Log("RELEASE_PATH_OK");
    }
}
"""
(assets/'Editor/ReleasePath.cs').write_text(code,encoding='utf8')
for name,flags in [('enabled',[]),('ordered',['-orderedDefinitions'])]:
    log=out/(name+'.log')
    result=subprocess.run(['D:/Unity/Versions/6000.3.22f1/Editor/Unity.exe','-batchmode','-nographics','-quit',
                           '-projectPath',out,'-executeMethod','ReleasePath.Run','-logFile',log,*flags])
    data=log.read_text(encoding='utf8',errors='replace')
    print(*[s for s in data.splitlines() if s.startswith('RELEASE_PATH')],sep=chr(10))
    result.check_returncode()
    assert 'RELEASE_PATH_OK' in data
    for f in assets.glob('DLS*.dll'):
        assert hashlib.sha256(f.read_bytes()).digest()==hashlib.sha256((managed/f.name).read_bytes()).digest()
