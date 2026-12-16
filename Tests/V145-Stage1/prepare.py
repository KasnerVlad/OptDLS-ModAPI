"""Prepare isolated Unity builds. Original player and ALU fixture stay read-only."""
import hashlib, shutil, sys
from pathlib import Path
base=Path(__file__).resolve().parent
repo=base.parents[1]
old=base.parent/'V14-ALU'
project=base/'scratch/project'
src=project/'Assets/Scripts'
def digest(p):
    return hashlib.sha256(p.read_bytes()).hexdigest()
def patch(name,before,after):
    p=src/name
    text=p.read_text(encoding='utf-8-sig')
    assert text.count(before)==1,(name,before)
    p.write_text(text.replace(before,after),encoding='utf-8')
def setup():
    for item in ('Assets','Packages','ProjectSettings'):
        shutil.copytree(repo/item,project/item)
def sync():
    for file in ('Simulation/AluProbe.cs','Simulation/Counters.cs'):
        if (src/file).exists():
            (src/file).write_text('// Only used in ALU experiments.\n')
    for p in (repo/'Assets').rglob('*.cs'):
        dest=project/p.relative_to(repo)
        if not dest.exists() or digest(dest)!=digest(p):
            shutil.copyfile(p,dest)
def trial(ref,name):
    source=old/'scratch/source'
    for row in (old/'fixture.sha256').read_text(encoding='utf8').splitlines():
        expected,file=row.split('  ',1)
        assert digest(source/file)==expected,file
    dest=base/name
    dest.mkdir()
    for file in ('program.csv','run.txt'):
        shutil.copyfile(old/ref/file,dest/file)
    (dest/'reference.txt').write_text(ref)
    shutil.copytree(source,dest/'scratch/Projects/32-bit Computer')
if __name__=='__main__':
    if sys.argv[1]=='init':setup()
    elif sys.argv[1]=='trial':trial(*sys.argv[2:])
    else:
        sync()
        if sys.argv[1] in ('profile','combined','speed'):
            from profile_alu import instrument
            instrument(sys.argv[1]!='speed')
        with (base/(sys.argv[1]+'.sha256')).open('w') as out:
            for p in sorted(src.rglob('*.cs')):
                print(digest(p),p.relative_to(project).as_posix(),sep='  ',file=out)
