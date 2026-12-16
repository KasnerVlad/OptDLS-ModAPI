"""All code injection is confined to a disposable copy of the Unity project."""
from pathlib import Path
import shutil,sys
here=Path(__file__).resolve().parent
sys.path.insert(0,str(here.parent/'V145-Stage1'))
import prepare as p
p.base=here
p.project=here/'scratch/project'
p.src=p.project/'Assets/Scripts'
if sys.argv[1]=='setup':
    p.setup()
    p.trial('M250-1','Mix')
    p.trial('M16-1','Short')
    sys.exit()
p.sync()
from profile_alu import instrument
instrument(False)
shutil.copyfile(here/'MaskProbe.cs',p.src/'Simulation/MaskProbe.cs')
p.patch('Simulation/AluProbe.cs','var lines=File.ReadAllLines', 'if(Array.IndexOf(Args,"-measureMasks")>=0) MaskProbe.Bench(Folder);\n            var lines=File.ReadAllLines')
p.patch('Simulation/AluProbe.cs','int n=Simulator.RunBatch','MaskProbe.Active=cursor>=949 && cursor<program.Length-56;\n                    int n=Simulator.RunBatch')
p.patch('Simulation/AluProbe.cs','Debug.Log("ALU_OK");','MaskProbe.Save(Folder);\n            Debug.Log("ALU_OK");')
p.patch('Simulation/EventPlan.cs','ready=current.TakeChunk(chunk);','ready=current.TakeChunk(chunk);\n                    if(MaskProbe.Active) MaskProbe.Leaf(ready,Math.Min(64,code.Length-64*chunk));')
p.patch('Simulation/EventPlan.cs','Op op=code[rank];\n                    if(op.DeliveryOnly)','Op op=code[rank];\n                    if(MaskProbe.Active) MaskProbe.Step(rank);\n                    if(op.DeliveryOnly)')
p.patch('Simulation/EventPlan.cs','if(defer) next.Mark(target);','if(MaskProbe.Active) MaskProbe.Request(target,defer,activeChunk);\n            if(defer) next.Mark(target);')
p.patch('Simulation/EventPlan.cs','RunGroup(rank,n,op.BitTable);','if(MaskProbe.Active) MaskProbe.Group(n);\n                                RunGroup(rank,n,op.BitTable);')
p.patch('Simulation/Kernel/Tree64.cs','public void MarkAll()', '''public void MarkMask(int leaf,ulong mask)
        {
            if(Layout.Count==0 || (uint)leaf>=Layout.Lengths[0]) throw new ArgumentOutOfRangeException();
            if(leaf==Layout.Lengths[0]-1) mask&=Layout.Tails[0];
            if(mask==0) return;
            if(single) { leafWord|=mask; return; }
            ulong prior=words[leaf];
            words[leaf]=prior|mask;
            if(prior!=0) return;
            int rank=leaf;
            for(int level=1;level<Layout.Offsets.Length;level++)
            {
                int at=Layout.Offsets[level]+(rank>>6);
                ulong old=words[at];
                words[at]=old|(1UL<<rank);
                if(old!=0) return;
                rank>>=6;
            }
        }

        public void MarkAll()''')
with (here/'source.sha256').open('w') as f:
    for a in sorted(p.src.rglob('*.cs')):
        print(p.digest(a),a.relative_to(p.project).as_posix(),sep='  ',file=f)
