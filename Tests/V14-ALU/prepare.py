"""Create a disposable instrumented Player project and an ALU fixture."""
from pathlib import Path
from hashlib import sha256
import json, shutil, sys
here=Path(__file__).resolve().parent
repo=here.parents[1]
dst=here/'scratch/project'
base=here/'scratch/source'
def sha(p):return sha256(p.read_bytes()).hexdigest()
def patch(name,before,after):
    path=dst/'Assets/Scripts'/name
    text=path.read_text(encoding='utf-8-sig')
    assert text.count(before)==1
    path.write_text(text.replace(before,after),encoding='utf8')

if __name__=='__main__':
    user=Path(sys.argv[1])
    dst.mkdir(parents=True)
    for d in ['Assets','Packages','ProjectSettings']:
        shutil.copytree(repo/d,dst/d)
    patch('SaveSystem/SavePaths.cs','Application.persistentDataPath','DLS.Simulation.AluProbe.Data')
    patch('Game/Main/UnityMain.cs','Main.LoadMainMenu();','DLS.Simulation.AluProbe.Open();')
    patch('Game/Main/UnityMain.cs','else Main.Update();','else Main.Update();\n\t\t\tDLS.Simulation.AluProbe.Frame();')
    patch('Game/Project/Project.cs','Simulator.LatchInputs(root, inputPins, recording ? null : inputChanges);','// External controller supplies every level at batch boundaries.')
    patch('Game/Project/Project.cs','Simulator.RunBatch(root, null, audio, count, ref synchronousRequests)','AluProbe.Run(root, audio, count, ref synchronousRequests)')
    shutil.copyfile(here/'AluProbe.cs',dst/'Assets/Scripts/Simulation/AluProbe.cs')
    (base/'Chips').mkdir(parents=True)
    for f in list((user/'Chips').glob('*.json'))+[user/'ProjectDescription.json']:
        shutil.copyfile(f,base/f.relative_to(user))
    def manifest(name):
        with (here/name).open('w',encoding='utf8') as stream:
            for f in sorted(base.rglob('*.json')):
                print(sha(f),f.relative_to(base).as_posix(),sep='  ',file=stream)
    manifest('original.sha256')
    path=base/'Chips/32-bit ALU&Reg.json'
    graph=json.loads(path.read_text(encoding='utf-8-sig'))
    alu=json.loads((base/'Chips/32-bit ALU 2.json').read_text(encoding='utf-8-sig'))
    op=next(p for p in alu['InputPins'] if p['Name']=='OpCode')
    owner=next(c['ID'] for c in graph['SubChips'] if c['Name']==alu['Name'])
    target=dict(PinOwnerID=owner,PinID=op['ID'])
    assert not any(w['TargetPinAddress']==target for w in graph['Wires'])
    assert len(graph['InputPins'])==53
    port=dict(graph['InputPins'][1],ID=1899420425,Name='Bench OpCode',Position=dict(x=-24.75,y=-42.5))
    assert all(x['ID']!=port['ID'] for k in ['InputPins','SubChips','OutputPins'] for x in graph[k])
    graph['InputPins'].append(port)
    graph['Wires'].append(dict(SourcePinAddress=dict(PinID=0,PinOwnerID=port['ID']),TargetPinAddress=target,ConnectionType=0,ConnectedWireIndex=-1,ConnectedWireSegmentIndex=-1,Points=[dict(x=0.,y=0.)]*2))
    path.write_text(json.dumps(graph,ensure_ascii=False),encoding='utf8')
    manifest('fixture.sha256')
