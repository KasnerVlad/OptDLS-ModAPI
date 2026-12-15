"""Record the exact player sources separately from the working tree at run time."""
from hashlib import sha256, file_digest
from pathlib import Path
import csv
import sys

tests=Path(__file__).resolve().parent
root=tests.parent
builds=root/'Builds'
out=tests/'V14-Report'
out.mkdir(exist_ok=True)
def digest(p):
    with p.open('rb') as f:
        return file_digest(f,'sha256').hexdigest()

def files(path):
    return {p.relative_to(path).as_posix():digest(p) for p in sorted(path.rglob('*')) if p.is_file()}

def read(path):
    return dict(line.split('  ',1)[::-1] for line in path.read_text(encoding='utf-8-sig').splitlines())

def verify():
    with (out/'preserved.csv').open('w',newline='') as f:
        w=csv.writer(f)
        w.writerow(['version','reference','files','different','extra'])
        for version,stage in [('v1.2','V12-Warm'),('v1.3','V13-Deadline'),('v1.3.1','V14-IdleFinal')]:
            expected=read(tests/stage/'build.sha256')
            actual=files(builds/version)
            diff=[k for k,v in expected.items() if actual.get(k)!=v]
            extra=set(actual)-set(expected)
            w.writerow([version,stage,len(expected),len(diff),len(extra)])
            print(version,len(expected),'mismatches',diff[:4],'extra',sorted(extra)[:4])

def provenance():
    by_build={
        'BusBuild':'BusRef BusSerial BusStudy BusChecks',
        'InputBuild':'InputTrace InputALU Both InputsOnly BusesOnly InputChecks',
        'MixedBuild':'MixedCheck',
        'MixedBuild2':'MixedCheck2',
        'CompileBuild':'Scalar Reorder Layout Widths Vector PrevWidth PrevScalar CPU CompileChecks',
        'ReleaseTestBuild2':'ReleaseWide',
        'ReleaseTestBuild3':'ReleaseWide3 ReleaseChecks FinalTrace FinalDiv FinalPrev Trial1 Trial2 Trial3 Trial4 Trial5 Trial6 Trial7 Drive8 Drive100 '+' '.join('Pair-v14-'+str(i) for i in range(1,8)),
        'ProfileBuild':'ProfileWide ProfileGC',
        'FinalBuild':'FinalChecks FinalAudit FinalWide FinalVariants Activity Latency OpeningFinal FurtherActivity RetestOff RetestOn RetestSerial RetestScalar',
    }
    with (out/'players.csv').open('w',newline='') as f:
        w=csv.writer(f)
        w.writerow(['trial','build','player_sources_sha256','checkout_at_start_matches_build'])
        for build,names in by_build.items():
            manifest=tests/('V14-'+build)/'sources.sha256'
            if not manifest.exists():continue
            for name in names.split():
                trial=tests/('V14-'+name)
                if not trial.exists():continue
                current=trial/'sources.sha256'
                w.writerow([name,build,digest(manifest),digest(manifest)==digest(current) if current.exists() else ''])
def release():
    folder=tests/'V14-Release'
    for manifest in [folder/'sources.sha256',tests/'V14-FinalBuild/sources.sha256']:
        assert all(digest(root/k)==v for k,v in read(manifest).items()),manifest
    actual=files(builds/'v1.4')
    for key in ('OptDLS.exe','OptDLS_Data/Managed/DLS.dll','OptDLS_Data/Plugins/x86_64/lib_burst_generated.dll'):
        print(key,actual[key])
    with (folder/'build.sha256').open('x',encoding='utf-8',newline='\n') as f:
        for name,value in actual.items():print(value,name,sep='  ',file=f)

if __name__=='__main__':
    verify()
    provenance()
    if '--release' in sys.argv:release()
