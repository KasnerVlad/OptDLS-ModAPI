from pathlib import Path
import shutil,sys
base=Path(__file__).resolve().parent
stage=base.parent/'V145-Stage1'
sys.path.insert(0,str(stage))
import prepare
from profile_alu import instrument

if sys.argv[1] in ('trial','trialRC3'):
    prepare.base=base if sys.argv[1]=='trial' else base/'Retest'
    prepare.trial(*sys.argv[2:])
else:
    if not prepare.project.exists():prepare.setup()
    prepare.sync()
    for item in (prepare.repo/'Assets').rglob('*.cs.meta'):
        dest=prepare.project/item.relative_to(prepare.repo)
        if not dest.exists():shutil.copyfile(item,dest)
    mode=sys.argv[1]
    if mode.startswith('phases'):
        # Instrument the isolated editor project. Keep both ALU and candidate binaries.
        name='Simulation/FrameProbe.cs'
        prepare.patch(name,'phase==0 ? 4 : phase==2 ? realTimeSeconds : 10',
                      'phase==0 ? 130 : phase==2 ? realTimeSeconds : 70')
        prepare.patch(name,'Debug.Log("FRAME_TEST_READY");','FramePhases.Install(); Debug.Log("FRAME_TEST_READY");')
        prepare.patch(name,'public static void Record()\n        {',
                      'public static void Record()\n        {\n            FramePhases.End();')
        prepare.patch(name,'internal static void BeginUpdate() => updateStart=Stopwatch.GetTimestamp();',
                      'internal static void BeginUpdate() { updateStart=Stopwatch.GetTimestamp(); FramePhases.Begin(Time.frameCount,phase); }')
        prepare.patch(name,'WriteLatency();','WriteLatency(); FramePhases.Save(Folder);')
        with (prepare.src/name).open('a',encoding='utf8') as f:
            f.write('\n'+(base/'FramePhases.cs').read_text(encoding='utf8'))
        prepare.patch('../Editor/SimulationBuild.cs','Builds/Candidate/Sim.exe','Builds/FrameTiming/Sim.exe')
    if mode.startswith('alu'):
        instrument(False)
        if mode=='aluRC3':
            prepare.patch('../Editor/SimulationBuild.cs','Builds/v1.4/OptDLS.exe','Builds/AluRC3/OptDLS.exe')
        prepare.patch('Simulation/AluProbe.cs','Debug.Log("ALU_OK");','''File.WriteAllText(Path.Combine(Folder,"plan.csv"),
                $"bypassed,bits,groups,lanes\\n{bypass},{bits},{groups},{lanes}\\n");
            Debug.Log("ALU_OK");''')
        prepare.patch('Simulation/AluProbe.cs','static int cursor,left,written;', 'static int cursor,left,written; static long bypass,bits,groups,lanes;')
        prepare.patch('Simulation/AluProbe.cs','finished=true;break;', '''var plan=Simulator.Plan;
                            bypass=plan.Bypassed; bits=plan.BitSteps; groups=plan.GroupCalls; lanes=plan.GroupLanes;
                            finished=true;break;''')
    with (base/(mode+'.sha256')).open('w',encoding='utf8') as out:
        for p in sorted(prepare.src.rglob('*.cs')):
            if p.read_text(encoding='utf-8-sig').startswith('// Only used in ALU experiments.'):continue
            print(prepare.digest(p),p.relative_to(prepare.project).as_posix(),sep='  ',file=out)
