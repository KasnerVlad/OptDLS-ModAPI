"""Isolated first-edit cost with pending feedback samples. Does not patch the working tree."""
import shutil
import sys
from alu import run, directory, UNITY, VERSION


def build(tag):
    out=directory(tag)
    project=out/'project'
    project.mkdir(parents=True)
    names=('Assets','Packages','ProjectSettings')
    for name in names:
        shutil.copytree(run.ROOT/name,project/name)
    run.manifest(out/'source.sha256',project,names)
    file=project/'Assets/Scripts/Simulation/SimulationTests.cs'
    text=file.read_text(encoding='utf-8-sig')
    anchor='VerifyFeedback145();\n                VerifyActive145();'
    assert text.count(anchor)==1
    text=text.replace(anchor,'''Simulator.Model=PropagationModel.SimpleDLS;
                var audio=new SimAudio();
                var circuit=new Circuit();
                var gate=library.GetChipDescription("AND");
                for(int i=0;i<1024;i++)
                {
                    var first=circuit.Gate("AND",circuit.Input());
                    var last=circuit.Gate("NOT",first);
                    circuit.Wire(last,new PinAddress(first.PinOwnerID,gate.InputPins[1].ID));
                    circuit.Output(first);
                    circuit.Output(last);
                }
                var desc=circuit.Description("first edit");
                using var log=new StreamWriter(folder+"/first.csv");
                log.WriteLine("pair,bound,edit_us,tick_us,hash");
                for(int i=-4;i<31;i++)
                {
                    ulong expected=0;
                    for(int j=0;j<2;j++)
                    {
                        bool bound=((i+j)&1)!=0;
                        EventPlan.BoundFeedback=bound;
                        Simulator.Reset(9);
                        var root=Simulator.BuildSimChip(desc,library);
                        for(int t=0;t<8;t++)
                        {
                            foreach(var pin in root.InputPins) pin.State=(uint)(t&1);
                            Simulator.RunSimulationStep(root,null,audio);
                        }
                        Check((Simulator.Plan.BoundSteps>0)==bound,"edit path");
                        long begin=Stopwatch.GetTimestamp();
                        Simulator.AddPin(root,996665,true,1);
                        Simulator.ApplyModifications();
                        long mid=Stopwatch.GetTimestamp();
                        Simulator.RunSimulationStep(root,null,audio);
                        long end=Stopwatch.GetTimestamp();
                        Simulator.RestoreViews();
                        ulong hash=Simulator.Plan.ActiveDigest(Digest(root,31)^Simulator.Pcg);
                        if(j==0) expected=hash;
                        else Check(expected==hash,"edit state");
                        double us=1e6/Stopwatch.Frequency;
                        if(i>=0) log.WriteLine($"{i},{bound},{(mid-begin)*us:F2},{(end-mid)*us:F2},{hash:x16}");
                    }
                }
                Simulator.Reset();''')
    file.write_text(text,encoding='utf8')
    run.manifest(out/'instrumented.sha256',project,names)
    run.launch(out,[UNITY,'-batchmode','-quit','-projectPath',project,'-executeMethod',
                    'SimulationBuild.Versioned','-simVersion',VERSION,'-simCheckBuild'],
               'Exiting batchmode successfully')
    run.manifest(out/'player.sha256',project/'Builds'/('v'+VERSION+'-test'))


if __name__=='__main__':
    build(*sys.argv[1:])
