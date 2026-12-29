"""Prepare an isolated copy for the UI and the FrameProbe round trip."""
import json
import shutil
from routes import BASE,VERSION,run,directory


def fixture():
    source=run.ROOT/'TestData/Projects/MainTest'
    dest=directory('OptDLS1454Check')
    shutil.copytree(source,dest)
    def load(name):
        return json.loads((dest/name).read_text(encoding='utf-8-sig'))
    def save(name,doc):
        (dest/name).write_text(json.dumps(doc,ensure_ascii=False,indent=2),encoding='utf8')
    desc=load('ProjectDescription.json')
    desc.update(ProjectName=dest.name,Prefs_SimPaused=True,Propagation=0,
                Prefs_SimTargetStepsPerSecond=2000,Prefs_SimStepsPerClockTick=16,
                StarredList=[dict(Name=x,IsCollection=False) for x in ('ROUTE8','CLOCK','D-LATCH')])
    layer=load('Chips/D-LATCH.json')
    child=load('Chips/NOT.json')['SubChips'][0]
    child.update(Position=dict(x=0,y=0),OutputPinColourInfo=[dict(PinColour=0,PinID=layer['OutputPins'][0]['ID'])])
    def address(owner,pin=0):
        return dict(PinOwnerID=owner,PinID=pin)
    def wire(a,b):
        return dict(SourcePinAddress=a,TargetPinAddress=b,ConnectionType=0,
                    ConnectedWireIndex=-1,ConnectedWireSegmentIndex=-1,Points=[dict(x=0,y=0)]*2)
    for i in range(1,9):
        child.update(Name=layer['Name'],ID=7100+i)
        name=f'ROUTE{i}'
        layer.update(Name=name,SubChips=[child],
                     Wires=[wire(address(p['ID']),address(child['ID'],p['ID'])) for p in layer['InputPins']]+
                           [wire(address(child['ID'],p['ID']),address(p['ID'])) for p in layer['OutputPins']])
        save(f'Chips/{name}.json',layer)
        desc['AllCustomChipNames'].append(name)
    save('ProjectDescription.json',desc)
    return dest


def replay(tag,build,source,chip='ROUTE8'):
    if chip not in ('ROUTE8','CHECK1454'):
        raise ValueError(chip)
    out=directory(tag)
    out.mkdir()
    project=out/'input'
    shutil.copytree(source,project)
    file=project/'ProjectDescription.json'
    doc=json.loads(file.read_text(encoding='utf-8-sig'))
    assert chip in doc['AllCustomChipNames']
    if chip=='CHECK1454':
        saved=json.loads((project/'Chips/CHECK1454.json').read_text(encoding='utf-8-sig'))
        assert [part['Name'] for part in saved['SubChips']]==['ROUTE8']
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
    for name in {chip,*(f'ROUTE{i}' for i in range(1,9))}:
        f=f'Chips/{name}.json'
        assert (project/f).read_bytes()==(out/'scratch/Projects/32-bit Computer'/f).read_bytes()


if __name__=='__main__':
    import sys
    if len(sys.argv)==1:
        fixture()
    else:
        replay(*sys.argv[1:])
