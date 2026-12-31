"""Create a distinct paused project for the ordinary Player. Never replace a save."""
from datetime import datetime
from pathlib import Path
import json
import shutil

here = Path(__file__).resolve().parent
name = 'OptDLS1457Check'
target = Path.home() / 'AppData/LocalLow/SebastianLague/Digital-Logic-Sim/Projects' / name


def prepare():
    work = here / 'scratch' / name
    shutil.copytree(here.parents[2] / 'TestData/Projects/MainTest', work)
    file = work / 'ProjectDescription.json'
    doc = json.loads(file.read_text(encoding='utf-8-sig'))
    doc.update(ProjectName=name, LastSaveTime=datetime.now().astimezone().isoformat(),
               Prefs_SimPaused=True, Propagation=0, Prefs_SimTargetStepsPerSecond=150,
               StarredList=[dict(Name='AND', IsCollection=False), dict(Name='NAND', IsCollection=False)])
    file.write_text(json.dumps(doc, indent=2, ensure_ascii=False), encoding='utf8')
    shutil.copytree(work, target)
    print(target)


if __name__ == '__main__':
    prepare()
