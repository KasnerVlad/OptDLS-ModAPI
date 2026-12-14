"""Run once from repo root. No changes to the repository checkout or live project."""
from pathlib import Path
import sys,hashlib,zipfile,io,subprocess,shutil,json,random,struct
root=Path(__file__).resolve().parent
work=root/'scratch'
revs={'original':'a28002c','v1':'7bd70dd','v1.1':'008f1e5','v1.2':'1c73291','v1.3':'363c90f'}
def sha(path):return hashlib.sha256(path.read_bytes()).hexdigest()
def prepare(project):
    work.mkdir()
    src=work/'inputs'
    (src/'Chips').mkdir(parents=True)
    with (root/'inputs.sha256').open('w',encoding='utf8') as out:
        for f in [project/'ProjectDescription.json',*sorted((project/'Chips').glob('*.json'))]:
            dest=src/f.relative_to(project)
            shutil.copyfile(f,dest)
            print(sha(dest),dest.relative_to(src).as_posix(),file=out)
    d=json.loads((src/'Chips/32-bit DivF.json').read_bytes())
    for field,names in [('InputPins',('A','B')),('OutputPins',('Reminder','Result'))]:
        assert [p['Name'] for p in d[field]]==[n+s for n in names for s in ('<<24','<<16','<<8','')]
        assert all(p['BitCount']==8 for p in d[field])
    assert sum(x['Name']=='32-bit 1-step DIV' for x in d['SubChips'])==32
    rng=random.Random(0x14D1F)
    pairs=work/'pairs.bin'
    seen=set()
    with pairs.open('wb') as f:
        while len(seen)<1048576:
            x=rng.getrandbits(64)
            if not x or not (x>>32) or x in seen or x==0x1ffffffff:continue
            f.write(struct.pack('<Q',x))
            seen.add(x)
    if (root/'pairs.bin').exists():
        assert sha(root/'pairs.bin')==sha(pairs)
    else:
        shutil.copyfile(pairs,root/'pairs.bin')
    (root/'pairs.sha256').write_text(sha(pairs)+'  pairs.bin\n')
    with (root/'versions.txt').open('w') as out:
        for name,rev in revs.items():
            project=work/name
            project.mkdir()
            print(name,subprocess.check_output(['git','rev-parse',rev],text=True).strip(),file=out)
            data=subprocess.check_output(['git','archive','--format=zip',rev,'Assets','Packages','ProjectSettings'])
            with zipfile.ZipFile(io.BytesIO(data)) as archive:archive.extractall(project)
            print(name,flush=True)

if __name__=='__main__':prepare(Path(sys.argv[1]))
