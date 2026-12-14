"""Build inputs for the three-way paired Player benchmark. Run in the project root."""
from pathlib import Path
import io, subprocess, zipfile
base=Path('Tests/V13-Regression')
base.mkdir(exist_ok=True)
for name,rev in [('pre','7e9c55f'),('stable','1c73291')]:
    dst=base/'scratch'/name
    dst.mkdir(parents=True)
    data=subprocess.check_output(['git','archive','--format=zip',rev,'Assets','Packages','ProjectSettings'])
    with zipfile.ZipFile(io.BytesIO(data)) as archive:
        archive.extractall(dst)
    harness=dst/'Assets/Scripts/Simulation/SimulationTests.cs'
    code=harness.read_text(encoding='utf-8-sig')
    assert '            CacheChecks();' in code and 'run<7;' in code
    # Identical stimulus and timing loop. One observation per fresh process.
    code=code.replace('            CacheChecks();','''            if(args.Contains("-pair13"))
            {
                Simulator.Pack=Simulator.Native=Simulator.UseTables=true;
                Simulator.Model=PropagationModel.SimpleDLS;
                library.InvalidatePlans();
                Measure("07");
                Simulator.Model=PropagationModel.Snapshot;
                Measure("07-snapshot");
                Simulator.Reset();
                Debug.Log("SIM_TEST_OK");
                return;
            }
            CacheChecks();''').replace('run<7;', 'run<1;')
    harness.write_text(code,encoding='utf-8')
    (base/(name+'-revision.txt')).write_text(subprocess.check_output(['git','rev-parse',rev],text=True),encoding='utf-8')
