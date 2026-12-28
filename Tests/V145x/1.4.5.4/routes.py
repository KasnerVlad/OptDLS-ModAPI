"""Matched benchmark builds. Only instrument isolated project copies."""
import csv
import os
from pathlib import Path
import shutil
import sys

HERE=Path(__file__).resolve().parent
sys.path.insert(0,str(HERE.parent))
import run
BASE=HERE/'scratch'
VERSION=HERE.name
OLD=HERE.parent/'1.4.5.3/scratch'
UNITY=os.environ.get('UNITY','D:/Unity/Versions/6000.3.22f1/Editor/Unity.exe')


def directory(tag):
    if not tag.isidentifier():
        raise ValueError(tag)
    return BASE/tag


def build(tag,side,mode='speed'):
    out=directory(tag)
    project=out/'project'
    project.mkdir(parents=True)
    names=('Assets','Packages','ProjectSettings')
    if side=='A':
        old=OLD/'Candidate'
        for row in (old/'source.sha256').read_text(encoding='utf8').splitlines():
            _,path=row.split(' ',1)
            target=project/path
            target.parent.mkdir(parents=True,exist_ok=True)
            shutil.copyfile(old/'project'/path,target)
    elif side=='B':
        for name in names:
            shutil.copytree(run.ROOT/name,project/name)
    else:
        raise ValueError(side)
    run.manifest(out/'source.sha256',project,names)
    if side=='A':
        assert (out/'source.sha256').read_bytes()==(old/'source.sha256').read_bytes()
    src=project/'Assets/Scripts/Simulation'
    shutil.copyfile(HERE/'Bench.cs',src/'RouteBench.cs')
    def patch(name,old,new):
        file=src/(name+'.cs')
        code=file.read_text(encoding='utf-8-sig')
        assert code.count(old)==1,(name,old)
        file.write_text(code.replace(old,new),encoding='utf8')
    patch('SimulationTests','if(args.Contains("-verifyActive145"))','''if(args.Contains("-routes"))
            {
                MeasureRoutes();
                Debug.Log("SIM_TEST_OK");
                return;
            }
            if(args.Contains("-verifyActive145"))''')
    if mode=='profile':
        shutil.copyfile(HERE/'Trace.cs',src/'RouteTrace.cs')
        patch('RouteBench','// profile begin','p.StartRoutes();')
        patch('RouteBench','// profile end','p.EndRoutes(folder,timed);')
        patch('CompiledTransfers','void ForwardThrough(SimPin port)','''void ForwardThrough(SimPin port)
        {
            long t=System.Diagnostics.Stopwatch.GetTimestamp();
            TraceCalls++;
            TraceBody(port);
            TraceTime+=System.Diagnostics.Stopwatch.GetTimestamp()-t;
        }
        void TraceBody(SimPin port)''')
        patch('EventPlan','if(defer) next.Mark(target);','''TraceMark(target,defer);
            if(defer) next.Mark(target);''')
        patch('EventPlan','Op op=SnapshotAt(rank);\n                    if(op.DeliveryOnly)','''Op op=SnapshotAt(rank);
                    if(op.Boundary) TraceBoundary++;
                    if(op.DeliveryOnly)''')
        patch('SimPin','internal void Copy(SimPin source)\n\t\t{','internal void Copy(SimPin source)\n\t\t{\n            EventPlan.TraceCopies++;')
    elif mode!='speed':
        raise ValueError(mode)
    run.manifest(out/'instrumented.sha256',project,names)
    run.launch(out,[UNITY,'-batchmode','-quit','-projectPath',project,'-executeMethod',
                    'SimulationBuild.Versioned','-simVersion',VERSION,'-simCheckBuild'],
               'Exiting batchmode successfully')
    run.manifest(out/'player.sha256',project/'Builds'/('v'+VERSION+'-test'))


def compare(tag,a,b,order,count,*keys):
    if order not in ('AB','BA') or count not in ('3','7'):
        raise ValueError(order)
    for index in range(int(count)):
        for side in (order if index%2==0 else order[::-1]):
            name=f'{tag}{index+1}{side}'
            player=a if side=='A' else b
            run_check(name,player,*keys)


def run_check(tag,player,*keys):
    import subprocess
    directory(tag)
    directory(player)
    subprocess.run([sys.executable,'-B',HERE.parent/'run.py','--version',VERSION,
                    'check',tag,player,'-routes',*keys],check=True)


if __name__=='__main__':
    if not __debug__:
        raise RuntimeError('Assertions required')
    {'build':build,'check':run_check,'pairs':compare}[sys.argv[1]](*sys.argv[2:])
