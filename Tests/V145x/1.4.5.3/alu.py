"""Isolated ALU player using the historical external microprogram."""
import os
import shutil
import sys
import re
from pathlib import Path

HERE = Path(__file__).resolve().parent
VERSION = HERE.name
BASE = HERE / 'scratch'
TESTS = HERE.parents[1]
sys.path[:0] = [str(HERE.parent), str(TESTS/'V145-Stage1')]
import run
import prepare as stage

REF = {'Short':'M16-1', 'Mix':'M250-1', 'Mid':'M250-1', 'Fast':'M4-1',
       'Clock':'ClockOnly', 'Held':'Held'}
UNITY = os.environ.get('UNITY', 'D:/Unity/Versions/6000.3.22f1/Editor/Unity.exe')


def directory(tag):
    if not re.fullmatch('[A-Za-z0-9_-]+',tag):
        raise ValueError(tag)
    return BASE/tag


def build(tag, mode, baseline=None):
    out = directory(tag)
    project = out/'project'
    project.mkdir(parents=True)
    names = ('Assets','Packages','ProjectSettings')
    if baseline:
        if mode!='ticks':
            raise ValueError("Timing overlays require mode ticks")
        original=directory(baseline)
        if (original/'mode.txt').read_text()!='speed':
            raise ValueError('Use the corresponding speed build')
        # The snapshot before Unity generated assets is recorded explicitly.
        for row in (original/'instrumented.sha256').read_text(encoding='utf8').splitlines():
            _,name=row.split(' ',1)
            dest=project/name
            dest.parent.mkdir(parents=True,exist_ok=True)
            shutil.copyfile(original/'project'/name,dest)
        run.manifest(out/'parent.sha256',project,names)
        if (out/'parent.sha256').read_bytes()!=(original/'instrumented.sha256').read_bytes():
            raise ValueError('Source was modified by Unity')
        shutil.copyfile(original/'source.sha256',out/'source.sha256')
    else:
        for name in names:
            shutil.copytree(run.ROOT/name,project/name)
        run.manifest(out/'source.sha256',project,names)
    stage.src = project/'Assets/Scripts'
    if not baseline:
        add_driver()
    if mode in ('profile','ticks'):
        add_timing(mode)
    (out/'mode.txt').write_text(mode)
    run.manifest(out/'instrumented.sha256',project,names)
    run.launch(out,[UNITY,'-batchmode','-quit','-projectPath',project,'-executeMethod',
                    'SimulationBuild.Versioned','-simVersion',VERSION], 'Exiting batchmode successfully')
    run.manifest(out/'player.sha256',project/'Builds'/('v'+VERSION))


def add_driver():
    from profile_alu import instrument
    instrument(False)
    probe = 'Simulation/AluProbe.cs'
    patch = stage.patch
    # The isolated copy is compiled without SIM_TEST. No probes in the release.
    with (stage.src/probe).open('a',encoding='utf8') as dest:
        dest.write('\n'+(HERE/'Metrics.cs').read_text(encoding='utf8'))
    publish='ViewedSimChip.IndexView();\n\t\t\tViewedChip.UpdateStateFromSim(ViewedSimChip, !CanEditViewedChip);'
    patch('Game/Project/Project.cs',publish,publish+'\n            AluMetrics.Publish();')
    patch(probe,'int n=Simulator.RunBatch','AluMetrics.Before(cursor,left==s.ticks);\n                    int n=Simulator.RunBatch')
    patch(probe,'done+=n; left-=n;', 'AluMetrics.After(n); done+=n; left-=n;')
    patch(probe,'renders[count++]=Time.renderedFrameCount;', 'AluMetrics.Frame(count);renders[count++]=Time.renderedFrameCount;')
    patch(probe,'stamp,rendered','stamp,rendered,frame,completed,published,revision,publications')
    patch(probe,'{renders[i]}','{renders[i]},{AluMetrics.Values(i)}')
    patch(probe,'Debug.Log("ALU_OK");','AluMetrics.Save(Folder); Debug.Log("ALU_OK");')


def add_timing(mode):
    patch=stage.patch
    step='Step(root, inputs, audio,done>0 && inputs==null && EventPlan.InputEvents);'
    patch('Simulation/Simulator.cs',step,'long stamp=Stopwatch.GetTimestamp(); '+step+' AluMetrics.Tick(stamp);')
    if mode=='ticks':
        # Only the existing opening timers are needed in this copy.
        opening=stage.src/'Game/Project/ProjectOpening.cs'
        opening.write_text(opening.read_text(encoding='utf-8-sig').replace(
            '#if SIM_TEST || UNITY_EDITOR','#if true'),encoding='utf8')
        probe='Simulation/AluProbe.cs'
        patch(probe,'static int recorded;', 'static int recorded; static long initial,allocated;')
        patch(probe,'if(!Active) return;', '''if(!Active)
            {
                if(Simulator.simulationFrame==1)
                {
                    initial=Stopwatch.GetTimestamp()-stamp;
                    allocated=GC.GetTotalMemory(false);
                }
                return;
            }''')
        patch(probe,'Array.Sort(ticks,0,recorded);','''Array.Sort(ticks,0,recorded);
            var p=Main.ActiveProject;
            File.WriteAllLines(Path.Combine(folder,"start.csv"),new[]{
                "compile_ms,bind_ms,plan_ms,first_tick,managed_bytes",
                FormattableString.Invariant($"{p.CompileMs},{p.BindMs},{p.PlanMs},{initial},{allocated}")});''')
    if mode=='profile':
        path='Simulation/CompiledTransfers.cs'
        file=stage.src/path
        code=file.read_text(encoding='utf-8-sig')
        assert code.count('TransitionCalls++;')==code.count('TransitionSteps+=steps;')>0
        code=code.replace('TransitionCalls++;','TransitionCalls++; long stamp=System.Diagnostics.Stopwatch.GetTimestamp();')
        code=code.replace('TransitionSteps+=steps;', '''TransitionSteps+=steps;
            if(AluMetrics.Active)
                AluMetrics.Run(steps, stamp, end%64==0, ready!=0, op.Region!=null);''')
        file.write_text(code,encoding='utf8')
        path='Simulation/EventPlan.cs'
        patch(path,'if(defer) next.Mark(target);','''if(AluMetrics.Active) AluMetrics.Mark(defer, defer ? next.Contains(target) : IsReady(target));
            if(defer) next.Mark(target);''')
        patch(path,'if(op.DeliveryOnly)\n                    {','''if(AluMetrics.Active && op.Boundary) AluMetrics.Boundaries++;
                    if(op.DeliveryOnly)
                    {''')
        patch(path,'QuietTicks++;','QuietTicks++; if(AluMetrics.Active) AluMetrics.Quiet++;')


def trial(tag, build, workload, *keys):
    out = directory(tag)
    src = directory(build)
    stage.base = BASE
    stage.trial(REF[workload],tag)
    if workload in ('Held','Clock'):
        keys=(*keys,'-controlWindow')
    if workload=='Mid':
        program=out/'program.csv'
        program.write_bytes(program.read_bytes().replace(b'\n250,',b'\n200,'))
        (out/'run.txt').write_text('mix 200 64\n')
    player=src/'project/Builds'/('v'+VERSION)
    run.manifest(out/'player.sha256',player)
    if (out/'player.sha256').read_bytes() != (src/'player.sha256').read_bytes():
        raise ValueError('Player changed')
    run.launch(out,[player/'OptDLS.exe','-screen-fullscreen','0','-screen-width','1280',
                    '-screen-height','720','-force-d3d11','-aluOut',out,*keys], 'ALU_OK')


if __name__=='__main__':
    action,tag,*args=sys.argv[1:]
    if action=='build':
        mode,*parent=args
        if mode not in ('speed','profile','ticks'):
            raise ValueError(mode)
        build(tag,mode,*parent)
    elif action=='run':
        trial(tag,*args)
    elif action=='suite':
        name,*cases=args
        for case in cases:
            trial(tag+'-'+case,name,case)
    elif action in ('pairs','control'):
        a,b,first,*cases=args
        if first not in ('AB','BA') or a==b:
            raise ValueError(args)
        for i in range(7 if action=='pairs' else 3):
            for case in cases:
                for side in (first if i%2==0 else first[::-1]):
                    trial(f'{tag}-{case}-{i+1}-{side}',a if side=='A' else b,case)
    else:
        raise ValueError(action)
