"""Check player contents, identify all inputs and make a redistributable Windows archive."""
from pathlib import Path
from hashlib import sha256
import sys, zipfile
base=Path(__file__).resolve().parent
repo=base.parents[1]
release=repo/'Builds/v1.4.5'
def digest(p):
    with p.open('rb') as f:
        return sha256(f.read()).hexdigest()
def check_manifest(root,manifest):
    rows=manifest.read_text(encoding='utf-8-sig').strip().splitlines()
    for row in rows:
        expected,file=row.split('  ',1)
        assert digest(root/file)==expected.lower(),file
    print(manifest.name,len(rows),'files OK')
check_manifest(repo,base/'previous.sha256')
check_manifest(repo,base/'rc3.sha256')
check_manifest(base.parent/'V14-ALU/scratch/source',base.parent/'V14-ALU/fixture.sha256')
dll=release/'OptDLS_Data/Managed/DLS.dll'
data=dll.read_bytes()
for name in [b'AluProbe',b'FrameProbe',b'SimulationTests',b'Verify145']:
    assert name not in data,name
for name in [b'CompileTransfers',b'ForwardThrough',b'CommitBit',b'TryPrimitive',b'TakeChunk',b'RunGroup']:
    assert name in data,name
print('Retail DLS.dll: runtime present, test entry points absent')
def manifest(name,files):
    with (base/name).open('w',encoding='utf8') as out:
        for p in sorted(files):
            print(digest(p),p.relative_to(repo).as_posix(),sep='  ',file=out)
def shipped(p):
    return p.is_file() and all('DoNotShip' not in name for name in p.parts) and p.suffix.lower()!='.pdb'
files=[p for p in release.rglob('*') if shipped(p)]
assert release/'OptDLS.exe' in files and release/'OptDLS_Data/Plugins/x86_64/lib_burst_generated.dll' in files
manifest('release.sha256',files)
test=base.parent/'V145-Stage1/scratch/project/Builds'
players=[test/'Candidate/Sim_Data/Managed/DLS.dll',base.parent/'V14-ALU/scratch/project/Builds/v1.4/OptDLS_Data/Managed/DLS.dll']
if (base/'AluBuildRC2').exists():
    players.append(test/'v1.4/OptDLS_Data/Managed/DLS.dll')
players.append(test/'Simulation/Sim_Data/Managed/DLS.dll')
if (base/'Retest/AluBuildRC3').exists():
    players.append(test/'AluRC3/OptDLS_Data/Managed/DLS.dll')
if (base/'PhaseRun').exists():
    players.append(test/'FrameTiming/Sim_Data/Managed/DLS.dll')
if (base/'Bank-V14-1').exists():
    players.append(repo/'Builds/Candidate/Sim_Data/Managed/DLS.dll')
    clone=base/'scratch/Checks/Regression_Data/Managed/DLS.dll'
    assert digest(clone)==digest(players[0])
    players.append(clone)
manifest('test-players.sha256',players)
if '--zip' in sys.argv:
    archive=release.parent/'OptDLS-v1.4.5-win64.zip'
    with zipfile.ZipFile(archive,'x',zipfile.ZIP_DEFLATED,compresslevel=5) as z:
        for p in sorted(files):
            z.write(p,p.relative_to(release.parent))
    with zipfile.ZipFile(archive) as z:
        assert z.testzip() is None
        for p in files:
            assert sha256(z.read(p.relative_to(release.parent).as_posix())).hexdigest()==digest(p)
    manifest('archive.sha256',[archive])
    print(len(files),'files verified in',archive)
