"""Matched benchmark builds. Only instrument isolated project copies."""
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
        if side=='B':
            patch('CompiledTransfers','BranchCopies+=targets.Length;',
                  'TraceCopies+=targets.Length; BranchCopies+=targets.Length;')
            patch('CompiledTransfers','WakeCurrent(target);','TraceMark(target,false); WakeCurrent(target);')
            patch('CompiledTransfers','void NotifySubscriber(int rank)\n        {',
                  'void NotifySubscriber(int rank)\n        {\n            TraceMark(rank,false); TraceSubscribers++;')
            patch('CompiledTransfers','pin.latestSourceID=hop.Source;', '''TraceCopies++;
                TraceEdges++;
                pin.latestSourceID=hop.Source;''')
            patch('CompiledTransfers','if(exitScheduled) return null;',
                  'if(exitScheduled) { TraceSaved++; return null; }')
            patch('RouteTrace','// map size','''if(routes!=null)
            {
                mapBytes=32+8*routes.Length;
                foreach(var path in routes)
                {
                    if(path==null) break;
                    paths++;
                    mapBytes+=32+16*path.Length;
                }
            }''')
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
    elif mode=='masks':
        shutil.copyfile(HERE/'Masks.cs',src/'RouteMasks.cs')
        patch('RouteBench','Simulator.Reset();', '''using(var edits=new StreamWriter(folder+"/edits.csv"))
            {
                edits.WriteLine("trial,apply,first,hash,pcg");
                for(int i=0;i<34;i++)
                {
                    Simulator.Reset(41);
                    root=Simulator.BuildSimChip(desc,lib);
                    Simulator.Prepare(root);
                    root.InputPins[1].State=1;
                    Run(4,false);
                    var owner=root;
                    for(int j=0;j<4;j++) owner=owner.GetSubChipFromID(901);
                    var child=owner.GetSubChipFromID(901);
                    var link=new PinAddress(901,child.InputPins[0].ID);
                    var a=new PinAddress(owner.InputPins[0].ID,0);
                    var b=new PinAddress(owner.InputPins[1].ID,0);
                    long startEdit=Stopwatch.GetTimestamp();
                    Simulator.RemoveConnection(owner,a,link);
                    Simulator.AddConnection(owner,b,link);
                    Simulator.ApplyModifications();
                    long applied=Stopwatch.GetTimestamp();
                    Simulator.RunSimulationStep(root,null,audio);
                    long endEdit=Stopwatch.GetTimestamp();
                    Check(child.InputPins[0].latestSourceID==b.PinOwnerID && child.InputPins[0].State==1,"edit");
                    edits.WriteLine($"{i},{applied-startEdit},{endEdit-applied},{Digest(root,31):x16},{Simulator.Pcg}");
                }
            }
            Simulator.Reset();''')
        if side=='B':
            patch('CompiledTransfers','WakeCurrent(target);','InputRequest(target,false); WakeCurrent(target);')
            patch('CompiledTransfers','void NotifySubscriber(int rank)\n        {',
                  'void NotifySubscriber(int rank)\n        {\n            InputRequest(rank,false);')
        patch('RouteBench','// profile begin','p.BeginMasks(timed);')
        patch('RouteBench','// profile end','p.SaveMasks(folder);')
        patch('EventPlan','if(defer) next.Mark(target);','''InputRequest(target,defer);
            if(defer) next.Mark(target);''')
        patch('EventPlan','ready=current.TakeChunk(chunk);','''ready=current.TakeChunk(chunk);
                    InputMask(chunk,ready);''')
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
