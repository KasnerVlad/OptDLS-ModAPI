"""Only the scratch copies are modified. Hand the changing levels to each logical step."""
from prepare import *
def change(path, fn):
    text=subprocess.check_output(['git','show',rev+':'+path.relative_to(dst).as_posix()]).decode('utf-8-sig')
    new=fn(text)
    assert text!=new,path
    path.write_text(new,encoding='utf8')
def simulator(s):
    a=s.index('public static void RunSimulationStep(')
    k=s.index('// Process' if name=='original' else 'if (ForceFull)',a)
    j=s.index('UpdateAudioState();',k)+len('UpdateAudioState();')
    before=s[:k].replace('Plan?.CanBatch==true','!DivProbe.Changing && Plan?.CanBatch==true').replace('Plan?.Mixed!=null','!DivProbe.Changing && Plan?.Mixed!=null')
    return before+'DivProbe.Before(rootSimChip);\n\t\t\t'+s[k:j]+'\n\t\t\tDivProbe.After(rootSimChip);'+s[j:]
for name,rev in revs.items():
    dst=work/name
    scripts=dst/'Assets/Scripts'
    change(scripts/'SaveSystem/SavePaths.cs',lambda s:s.replace('Application.persistentDataPath','DLS.Simulation.DivProbe.Data'))
    change(scripts/'Game/Main/UnityMain.cs',lambda s:s.replace('Main.LoadMainMenu();','DLS.Simulation.DivProbe.Open();').replace('else Main.Update();','else Main.Update();\n\t\t\tDLS.Simulation.DivProbe.Frame();'))
    change(scripts/'Simulation/Simulator.cs',simulator)
    target=scripts/'Simulation/DivProbe.cs'
    target.write_text(('' if name=='original' else '#define FORK\n')+(root/'DivProbe.cs').read_text(),encoding='utf8')
    editor=dst/'Assets/Editor'
    editor.mkdir(exist_ok=True)
    (editor/'DivBuild.cs').write_text("""using UnityEditor;
public static class DivBuild {
    public static void Run(){
        var r=BuildPipeline.BuildPlayer(new BuildPlayerOptions {
            scenes=new[]{"Assets/Build/DLS.unity"}, locationPathName="Builds/Test.exe",
            target=BuildTarget.StandaloneWindows64, options=BuildOptions.None
        });
        if(r.summary.result!=UnityEditor.Build.Reporting.BuildResult.Succeeded)throw new System.Exception("Build failed");
    }
}""")
    print(name,sha(target))
