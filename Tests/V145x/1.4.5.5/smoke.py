"""Add two tri-state drivers to a private copy of the old MainTest project."""
import json
import shutil
from buses import alu, local as directory
from alu import run, VERSION


def fixture():
    dest=directory('OptDLS1455Check')
    shutil.copytree(run.ROOT/'TestData/Projects/MainTest',dest)
    def load(name):
        return json.loads((dest/name).read_text(encoding='utf-8-sig'))
    def save(name,data):
        (dest/name).write_text(json.dumps(data,ensure_ascii=False,indent=2),encoding='utf8')
    doc=load('ProjectDescription.json')
    doc.update(ProjectName=dest.name,Prefs_SimPaused=True,Propagation=0,
               Prefs_SimTargetStepsPerSecond=10000,Prefs_SimStepsPerClockTick=16,
               StarredList=[dict(Name=x,IsCollection=False) for x in ('HELD5','NAND')])
    part=load('Chips/NOT.json')
    def component(name,i,x,y,pin=2):
        return dict(Name=name,ID=i,Position=dict(x=x,y=y),
                    OutputPinColourInfo=[dict(PinID=pin,PinColour=0)])
    def wire(a,b,p=0):
        return dict(SourcePinAddress=dict(PinOwnerID=a,PinID=2 if a in (101,102,103) else 1 if a==104 else 0),
                    TargetPinAddress=dict(PinOwnerID=b,PinID=p),ConnectionType=0,
                    ConnectedWireIndex=-1,ConnectedWireSegmentIndex=-1,Points=[dict(x=0,y=0)]*2)
    data=part['InputPins'][0]['ID']
    out=part['OutputPins'][0]['ID']
    bus=component('BUS-1',104,1,0,1)
    bus.update(InternalData=[105,0])
    terminus=component('BUS-TERMINUS-1',105,3,0)
    terminus.update(InternalData=[104,0],OutputPinColourInfo=None)
    part.update(Name='HELD5',SubChips=[component('NAND',101,-4,1),
                component('3-STATE BUFFER',102,-1,1),component('3-STATE BUFFER',103,-1,-1),bus,terminus],
                Wires=[wire(data,101),wire(data,101,1),wire(101,102),wire(101,102,1),
                       wire(101,103),wire(data,103,1),wire(102,104),wire(103,104),wire(104,out)])
    doc['AllCustomChipNames'].append('HELD5')
    save('Chips/HELD5.json',part)
    save('ProjectDescription.json',doc)
    return dest


def replay(tag,build,source,chip='HELD5'):
    if chip not in ('HELD5','CHECK1455'):
        raise ValueError(chip)
    out=directory(tag)
    out.mkdir()
    project=out/'input'
    shutil.copytree(source,project)
    file=project/'ProjectDescription.json'
    doc=json.loads(file.read_text(encoding='utf-8-sig'))
    assert chip in doc['AllCustomChipNames']
    if chip=='CHECK1455':
        saved=json.loads((project/'Chips/CHECK1455.json').read_text(encoding='utf-8-sig'))
        assert [part['Name'] for part in saved['SubChips']]==['HELD5']
    doc['ProjectName']='32-bit Computer'
    file.write_text(json.dumps(doc),encoding='utf8')
    player=directory(build)/'project/Builds'/('v'+VERSION+'-test')
    run.manifest(out/'player.sha256',player)
    assert (out/'player.sha256').read_bytes()==(directory(build)/'player.sha256').read_bytes()
    run.launch(out,[player/'OptDLS.exe','-screen-fullscreen','0','-screen-width','1280',
                    '-screen-height','720','-force-d3d11','-frameTest',out,project,
                    '-frameChip',chip,'-unlimitedTrial','-frameUnlimitedSeconds','10'],
               'FRAME_TEST_OK')
    assert (out/'stimulus.txt').read_text(encoding='utf-8-sig').splitlines()[0]==chip
    for name in {chip,'HELD5'}:
        f=f'Chips/{name}.json'
        assert (project/f).read_bytes()==(out/'scratch/Projects/32-bit Computer'/f).read_bytes()


if __name__=='__main__':
    import sys
    if len(sys.argv)==1:
        fixture()
    else:
        replay(*sys.argv[1:])

