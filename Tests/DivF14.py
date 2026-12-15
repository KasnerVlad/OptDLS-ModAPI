"""Prepare an isolated copy of the current sources for the per-tick DivF UI benchmark."""
import hashlib
import shutil
from pathlib import Path

tests=Path(__file__).resolve().parent
repo=tests.parent
bench=tests/'V14-DivF'
out=tests/'V14-Graphics'
dst=out/'scratch'/'project'

def sha(p):
    with p.open('rb') as f:
        return hashlib.file_digest(f,'sha256').hexdigest()

def patch(name,*pairs):
    path=dst/'Assets/Scripts'/name
    s=path.read_text(encoding='utf-8-sig')
    for a,b in pairs:
        assert s.count(a)==1,(name,a)
        s=s.replace(a,b)
    path.write_text(s,encoding='utf8')

if __name__=='__main__':
    dst.mkdir(parents=True)
    for folder in ('Assets','Packages','ProjectSettings'):
        shutil.copytree(repo/folder,dst/folder)
    patch('SaveSystem/SavePaths.cs',('Application.persistentDataPath','DLS.Simulation.DivProbe.Data'))
    patch('Game/Main/UnityMain.cs',('Main.LoadMainMenu();','DLS.Simulation.DivProbe.Open();'),
          ('else Main.Update();','else Main.Update();\n\t\t\tDLS.Simulation.DivProbe.Frame();'))
    patch('Simulation/Simulator.cs',
          ('Plan?.Mixed!=null','!DivProbe.Changing && Plan?.Mixed!=null'),
          ('Plan?.CanBatch==true','!DivProbe.Changing && Plan?.CanBatch==true'),
          ('done>0 && inputs==null && EventPlan.InputEvents','!DivProbe.Changing && done>0 && inputs==null && EventPlan.InputEvents'),
          ('if (ForceFull) Plan?.Refresh();','DivProbe.Before(rootSimChip);\n\t\t\tif (ForceFull) Plan?.Refresh();'),
          ('needsOrderPass=false;\n\n\t\t\tUpdateAudioState();','needsOrderPass=false;\n\n\t\t\tUpdateAudioState();\n\t\t\tDivProbe.After(rootSimChip);'))
    probe=(bench/'DivProbe.cs').read_text().replace('if((index&1)==0)','if((phase==2 && Array.IndexOf(Args,"-hold")>=0) || (index&1)==0)')
    (dst/'Assets/Scripts/Simulation/DivProbe.cs').write_text('#define FORK\n'+probe,encoding='utf8')
    with (out/'probes.sha256').open('w') as f:
        for p in sorted((dst/'Assets/Scripts').rglob('*.cs')):
            if p.stem in ('DivProbe','Simulator','SavePaths','UnityMain'):
                print(sha(p),p.relative_to(dst).as_posix(),sep='  ',file=f)
    for label,source in [('Previous',bench/'scratch/inputs'),('Current',tests/'V14-IdleFinal/scratch/Projects/32-bit Computer')]:
        for mode in ('Hold','Pairs'):
            folder=tests/f'V14-Graphics{label}{mode}'
            scratch=folder/'scratch/Projects/32-bit Computer'
            shutil.copytree(source/'Chips',scratch/'Chips')
            shutil.copyfile(source/'ProjectDescription.json',scratch/'ProjectDescription.json')
            with (folder/'inputs.sha256').open('w',encoding='utf8') as f:
                for p in sorted(scratch.rglob('*.json')):
                    print(sha(p),p.relative_to(scratch).as_posix(),sep='  ',file=f)
                print(sha(bench/'pairs.bin'),'pairs.bin',sep='  ',file=f)
