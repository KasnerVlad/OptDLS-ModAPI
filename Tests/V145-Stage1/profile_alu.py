from prepare import patch,src,base,old
import shutil

def instrument(profile):
    patch('SaveSystem/SavePaths.cs','Application.persistentDataPath','DLS.Simulation.AluProbe.Data')
    patch('Game/Main/UnityMain.cs','Main.LoadMainMenu();','DLS.Simulation.AluProbe.Open();')
    patch('Game/Main/UnityMain.cs','else Main.Update();','else Main.Update();\n            DLS.Simulation.AluProbe.Frame();')
    patch('Game/Project/Project.cs','Simulator.LatchInputs(root, inputPins, recording ? null : inputChanges);','// AluProbe supplies the inputs.')
    patch('Game/Project/Project.cs','Simulator.RunBatch(root, null, audio, count, ref synchronousRequests)','AluProbe.Run(root, audio, count, ref synchronousRequests)')
    shutil.copyfile(old/'AluProbe.cs',src/'Simulation/AluProbe.cs')
    if not profile:return
    shutil.copyfile(base/'Counters.cs',src/'Simulation/Counters.cs')
    patch('Simulation/AluProbe.cs','int n=Simulator.RunBatch','Counters.Active=cursor>=949 && cursor<program.Length-56;\n                    int n=Simulator.RunBatch')
    patch('Simulation/AluProbe.cs','Debug.Log("ALU_OK");','Counters.Save(Folder);\n            Debug.Log("ALU_OK");')
    patch('Simulation/Simulator.cs','Step(root, inputs, audio,done>0 && inputs==null && EventPlan.InputEvents);',
        'Step(root, inputs, audio,done>0 && inputs==null && EventPlan.InputEvents);\n                if(Counters.Active) Counters.Tick(root, Pcg);')
    path='Simulation/EventPlan.cs'
    patch('Simulation/Kernel/Tree64.cs','public bool Full(int chunk)', 'public ulong Bits(int chunk) => single ? leafWord : words[chunk];\n        public bool Full(int chunk)')
    patch(path,'bool full=current.Full(chunk);','bool full=current.Full(chunk);\n                if(Counters.Active) Counters.Leaf(current.Bits(chunk),Math.Min(64,code.Length-64*chunk));')
    patch(path,'if(op.DeliveryOnly)\n                    {','if(Counters.Active) Counters.Operations++;\n                    if(op.DeliveryOnly)\n                    {\n                        if(Counters.Active) Counters.Delivery++;')
    patch(path,'QuietTicks++;','QuietTicks++; if(Counters.Active) Counters.Quiet++;')
    patch(path,'if(defer) next.Mark(target);','if(Counters.Active) Counters.Marks[(defer?2:0)+((defer?next.Contains(target):IsReady(target))?1:0)]++;\n            if(defer) next.Mark(target);')
    path='Simulation/EventBuses.cs'
    patch(path,'if(b.Random) b.Dirty=true;', '''if(Counters.Active) Counters.Reasons[b.Random ? 0 : b.Dirty ? 1 : b.Transient ? (b.CanSkipReplay ? 2 : 3) : 4]++;
                if(b.Random) b.Dirty=true;''')
    patch(path,'if(producer>=0) b.Dirty=true;', 'if(Counters.Active && producer>=0) Counters.DriverChanges++;\n            if(producer>=0) b.Dirty=true;')
    patch(path,'Mark(dest.Consumer,op.Rank,false);\n                        dest.lastUpdatedFrameIndex','if(Counters.Active) Counters.Replays++;\n                        Mark(dest.Consumer,op.Rank,false);\n                        dest.lastUpdatedFrameIndex')
    patch(path,'if(touched) Mark(dest.Consumer,op.Rank,false);','if(Counters.Active) Counters.Resolved[conflict?0:initial!=dest.State?1:touched?2:3]++;\n                if(touched) Mark(dest.Consumer,op.Rank,false);')
