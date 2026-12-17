"""Publish a separate local candidate. Never replace an earlier build."""
from pathlib import Path
import shutil,zipfile,hashlib,sys
from analyze import repo,base,digest,verify,prefix
verify()
assert prefix.isalnum() and prefix.startswith('RC')
source=base/'scratch/project/Builds/v1.4.5'
out=repo/'Builds'/('v1.4.5-'+prefix)
archive=repo/'Builds'/('OptDLS-v1.4.5-'+prefix+'-win64.zip')
def manifest(folder,name):
    rows=(base/folder/'source.sha256').read_text(encoding='utf-8-sig').splitlines()
    for line in rows:
        h,path=line.split('  ',1)
        assert digest(repo/path)==h.lower(),path
    assert 'Exiting batchmode successfully' in (base/folder/'player.log').read_text(errors='replace')
    return rows
assert manifest(prefix+'Build','test')==manifest(prefix+'Retail','release')
assert (source/'OptDLS.exe').is_file()
assert (source/'OptDLS_Data/Plugins/x86_64/lib_burst_generated.dll').is_file()
dll=(source/'OptDLS_Data/Managed/DLS.dll').read_bytes()
if (base/(prefix+'Check')/'lut-slots145.csv').exists():
    assert manifest(prefix+'ALU','alu')==manifest(prefix+'Retail','release')
    for key in [b'LutSlots',b'EditSnapshotConflict',b'BindSnapshotChoices']:
        assert key in dll,key
for key in [b'TrackResolver',b'RunFeedback',b'ArrangeIndependentBits',b'TrySnapshotSection',b'OpenRoot']:
    assert key in dll,key
for key in [b'FrameProbe',b'Verify145',b'AluProbe',b'SimulationTests',b'PageProbe',b'FramePhases',b'FeedbackProbe']:
    assert key not in dll,key
files=sorted(p for p in source.rglob('*') if p.is_file() and p.suffix.lower()!='.pdb' and not any('DoNotShip' in part for part in p.parts))
if not out.exists():
    out.mkdir()
    for p in files:
        dst=out/p.relative_to(source)
        dst.parent.mkdir(exist_ok=True,parents=True)
        shutil.copy2(p,dst)
allfiles=sorted(p for p in out.rglob('*') if p.is_file())
assert len(allfiles)==len(files)
for p in files:
    assert digest(out/p.relative_to(source))==digest(p)
if not archive.exists():
    with zipfile.ZipFile(archive,'x',compression=zipfile.ZIP_DEFLATED,compresslevel=5) as z:
        for p in allfiles:z.write(p,p.relative_to(out))
with zipfile.ZipFile(archive) as z:
    assert len(z.namelist())==len(allfiles)
    for p in allfiles:assert hashlib.sha256(z.read(p.relative_to(out).as_posix())).hexdigest()==digest(p)
with (base/(prefix+'-release.sha256')).open('w',encoding='utf8') as stream:
    for p in [archive,*allfiles]:print(digest(p),p.relative_to(repo).as_posix(),sep='  ',file=stream)
print(len(files),out,archive,digest(archive))
