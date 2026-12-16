"""Apply instrumentation to the isolated test Player only."""
from pathlib import Path
import sys
here=Path(__file__).resolve().parent
sys.path.insert(0,str(here.parent/'V145-Stage1'))
import prepare as stage
stage.base=here
stage.project=here/'scratch/project'
stage.src=stage.project/'Assets/Scripts'
if sys.argv[1]=='trial':
    stage.trial(*sys.argv[2:])
    raise SystemExit
stage.sync()
if sys.argv[1]=='diagnose':
    src='Simulation/FrameProbe.cs'
    stage.patch(src,'Debug.Log("FRAME_TEST_READY");','FramePhases.Install(); PageProbe.Start(); Debug.Log("FRAME_TEST_READY");')
    stage.patch(src,'public static void Record()\n        {','public static void Record()\n        {\n            FramePhases.End();')
    stage.patch(src,'internal static void BeginUpdate() => updateStart=Stopwatch.GetTimestamp();',
                'internal static void BeginUpdate() { updateStart=Stopwatch.GetTimestamp(); FramePhases.Begin(Time.frameCount,phase); }')
    stage.patch(src,'WriteLatency();','WriteLatency(); FramePhases.Save(Folder); PageProbe.Save(Folder);')
    with (stage.src/src).open('a',encoding='utf8') as dest:
        for p in (here.parent/'V145-Release/FramePhases.cs',here/'PageProbe.cs'):
            dest.write('\n'+p.read_text(encoding='utf-8-sig').replace('Window[100000]','Window[300000]'))
    stage.patch('../Editor/SimulationBuild.cs','Builds/Candidate/Sim.exe','Builds/OS/Sim.exe')
elif sys.argv[1]=='alubuild':
    from profile_alu import instrument
    instrument(False)
    stage.patch('../Editor/SimulationBuild.cs','Builds/v1.4/OptDLS.exe','Builds/ALU/OptDLS.exe')
elif sys.argv[1]!='reset':
    raise ValueError(sys.argv[1])
