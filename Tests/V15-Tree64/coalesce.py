"""Isolated comparison of direct requests and deferred masks per operation."""
from pathlib import Path
import sys
here=Path(__file__).resolve().parent
sys.path.insert(0,str(here.parent/'V145-Stage1'))
import prepare as p
p.base=here
p.project=here/'scratch/project'
p.src=p.project/'Assets/Scripts'
if len(sys.argv)>1:
    p.trial(*sys.argv[1:])
    sys.exit()
from profile_alu import instrument
tree=p.src/'Simulation/Kernel/Tree64.cs'
experimental=tree.read_text(encoding='utf8')
assert 'public void MarkMask' in experimental,'run bench.py prepare first'
p.sync()
tree.write_text(experimental,encoding='utf8')
instrument(False)
(p.src/'Simulation/MaskProbe.cs').write_text('// Timed player excludes all counters.\n')
p.patch('../Editor/SimulationBuild.cs','Builds/v1.4/OptDLS.exe','Builds/Queues/OptDLS.exe')
s='Simulation/EventPlan.cs'
p.patch(s,'bool IsReady(int rank) => (rank>>6)==activeChunk ? (ready & (1UL<<rank))!=0 : current.Contains(rank);','''static readonly bool BatchMarks=Array.IndexOf(Environment.GetCommandLineArgs(),"-batchMarks")>=0;
        int bufferedLeaf=-1;
        ulong buffered;
        bool delayed;
        void FlushLeaf()
        {
            if(bufferedLeaf<0) return;
            (delayed?next:current).MarkMask(bufferedLeaf,buffered);
            bufferedLeaf=-1;
            buffered=0;
        }
        void Accumulate(int target,bool defer)
        {
            int leaf=target>>6;
            if(bufferedLeaf!=leaf || delayed!=defer)
            {
                FlushLeaf();
                bufferedLeaf=leaf;
                delayed=defer;
            }
            buffered|=1UL<<target;
        }
        bool FinishOperation()
        {
            if(bufferedLeaf>=0) FlushLeaf();
            return ready!=0;
        }
        bool IsReady(int rank)
        {
            if(BatchMarks && !delayed && (rank>>6)==bufferedLeaf && (buffered & (1UL<<rank))!=0) return true;
            return (rank>>6)==activeChunk ? (ready & (1UL<<rank))!=0 : current.Contains(rank);
        }''')
p.patch(s,'if(defer) next.Mark(target);','''if(BatchMarks && activeChunk>=0 && (defer || (target>>6)!=activeChunk)) Accumulate(target,defer);
            else if(defer) next.Mark(target);''')
p.patch(s,'} while(local ? ready!=0 : current.Pending(chunk));','} while(local ? (BatchMarks ? FinishOperation() : ready!=0) : current.Pending(chunk));')
p.patch(s,'// A failed operation has already been taken.','if(BatchMarks) FlushLeaf();\n                // A failed operation has already been taken.')
with (here/'queues.sha256').open('w') as f:
    for a in sorted(p.src.rglob('*.cs')):
        print(p.digest(a),a.relative_to(p.project).as_posix(),sep='  ',file=f)
