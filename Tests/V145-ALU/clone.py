from pathlib import Path
from hashlib import sha256
import shutil
here=Path(__file__).resolve().parent
bench=here.parent/'V14-ALU'
folder=here/'scratch/project'
def sha(p):return sha256(p.read_bytes()).hexdigest()
if __name__=='__main__':
    original=bench/'scratch/project'
    for line in (bench/'instrumented.sha256').read_text().splitlines():
        digest,name=line.split('  ',1)
        if name.startswith('Assets/'):
            assert sha(original/name)==digest,name
    for item in ['Assets','Packages','ProjectSettings']:
        shutil.copytree(original/item,folder/item)
    for line in (here.parent/'V14-Release/sources.sha256').read_text().splitlines():
        digest,name=line.split('  ',1)
        if not name.endswith(('Project.cs','SavePaths.cs','UnityMain.cs')):
            assert sha(folder/name)==digest,name
