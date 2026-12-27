"""Validate one candidate without changing raw measurements."""
from pathlib import Path
import csv, hashlib, json, math, sys
from statistics import median
from collections import defaultdict
base=Path(__file__).resolve().parent
repo=base.parents[1]
prefix=sys.argv[1] if len(sys.argv)>1 else 'RC4'
def read(path):
    with path.open(encoding="utf-8-sig", newline="") as f:
        return list(csv.DictReader(f))
def save(name,rows):
    if not rows:return
    with (base/(prefix+'-'+name+'.csv')).open('w',encoding='utf8',newline='') as f:
        w=csv.DictWriter(f,fieldnames=rows[0].keys())
        w.writeheader()
        w.writerows(rows)
def pct(a,p):return sorted(a)[math.ceil(len(a)*p/100)-1]
def digest(p):return hashlib.sha256(p.read_bytes()).hexdigest()
def verify_ordered_wires(path):
    rows=read(path)
    branches=(path.parent/'branch-wires145.csv').exists()
    groups=defaultdict(list)
    for r in rows:
        groups[r['case'],int(r['size']),int(r['mode'])].append(r)
    sizes={'parallel':(1,65,513,4096),'chain':(129,513,1536),'cycles':(129,513,1536)}
    assert set(groups)=={(k,n,m) for k,ns in sizes.items() for n in ns for m in range(3)}
    summary=[]
    for kind,ns in sizes.items():
        parallel=kind=='parallel'
        for n in ns:
            reference=groups[kind,n,0]
            # Early runs end at tick 17. Later runs also break and restore a link.
            break_test=kind=='chain' and len(reference)>18
            ticks=57 if parallel else 22 if break_test else 18
            for mode in range(3):
                g=groups[kind,n,mode]
                assert [int(r['tick']) for r in g]==list(range(ticks))
                for a,b in zip(reference,g):
                    assert all(a[k]==b[k] for k in ('draws','pcg','hash','metadata')),b
                if mode!=2:
                    assert all(int(r['indexed'])==0 for r in g)
                elif parallel:
                    assert all(int(r['ordered'])==0 for r in g[2:51]+[g[53],g[56]])
                    assert all(0<int(r['executed'])<=3 for r in g[2:50])
                    assert all(int(g[t]['ordered'])==n for t in [51,52])
                    if n>1: assert all(int(g[t]['ordered'])==(0 if branches else n) for t in [54,55])
                else:
                    if n>=256: assert int(g[0]['indexed'])>0
                    if kind=='cycles': assert int(g[0]['draws'])==1+n//3
                    if break_test:
                        assert all(int(r['ordered'])==0 for r in g[2:18]+[g[21]])
                        assert all(int(r['ordered'])==(0 if branches else n) for r in g[18:21])
                # Keep the initial edit separate from repeated insert/remove pairs.
                samples=g[4:50 if parallel else 18]
                us=[float(r['total_us']) for r in samples]
                through=broken=None
                if break_test:
                    # Use the same ticks for the full compiler and both local modes.
                    propagated=[10,11,14,15]
                    if mode==2:
                        assert [int(r['tick']) for r in samples if int(r['executed'])>=n]==propagated
                    through=round(median(float(g[t]['total_us']) for t in propagated),3)
                    broken=median(float(r['total_us']) for r in g[18:21])
                summary.append(dict(case=kind,size=n,mode=mode,samples=len(us),
                    first_us=float(g[2]['total_us']),apply_us=round(median(float(r['apply_us']) for r in samples),3),
                    p50_us=round(median(us),3),p95_us=pct(us,95),
                    propagated_us=through,break_restore_us=broken,
                    ordered=median(int(r['ordered']) for r in samples),
                    indexed=median(int(r['indexed']) for r in samples),
                    max_ops=max(int(r['executed']) for r in samples)))
    print('ordered wire traces',len(rows))
    return summary

def verify_branches(path):
    groups=defaultdict(list)
    for r in read(path): groups[int(r['diamonds']),int(r['mode'])].append(r)
    sizes=(1,16,33,129,384)
    assert set(groups)=={(n,m) for n in sizes for m in range(3)}
    for n in sizes:
        for mode in range(3):
            g=groups[n,mode]
            assert [int(r['tick']) for r in g]==list(range(50))
            for a,b in zip(groups[n,0],g):
                assert all(a[k]==b[k] for k in ('draws','pcg','hash','metadata','late')),b
            if mode==2:
                assert all((r['ordered'],r['permutations'],r['visited'])==('0','1','0') for r in g[2:34])
                assert all(int(r['ordered'])==4*n for r in g[34:36])
                for r in g[36:49]:
                    assert int(r['ordered'])==(4*n if int(r['late']) else 0)
                assert g[49]['ordered']=='0'
            else:
                assert all(int(r['ordered'])==4*n for r in g[2:34])
    print('branched wire traces',sum(map(len,groups.values())))
    return groups

def verify_sparse_order(path):
    groups=defaultdict(list)
    for r in read(path):
        groups[r['linked'],int(r['size']),int(r['mode'])].append(r)
    sizes=(63,64,65,129,513,4097)
    assert set(groups)=={(link,n,m) for link in ('False','True') for n in sizes for m in range(3)}
    for (link,n,m),g in groups.items():
        assert [int(r['tick']) for r in g]==list(range(44))
        for a,b in zip(groups[link,n,0],g):
            assert all(a[k]==b[k] for k in ('draws','pcg','hash','metadata')),b
        if m!=2 or n<64:
            assert all(int(r['sparse'])==0 for r in g)
            if m: assert all(int(r['choices'])==n for r in g[2:34])
            continue
        for t in range(2,44):
            assert int(g[t]['sparse'])==int(not (n<=129 and t==38))
            assert int(g[t]['scans'])<=n
        assert int(g[2]['scans'])==n
        for r in g[3:34]:
            assert (int(r['members']),int(r['peer_stamps']),int(r['scans']))==(4,4,0)
            assert 0<int(r['choices'])<=18
    print('sparse order traces',sum(map(len,groups.values())))
    return groups

def verify_changing_order(path):
    rows=read(path)
    groups=defaultdict(list)
    for r in rows: groups[int(r['size']),int(r['mode'])].append(r)
    history='recovered' in rows[0]
    slots=(64,4) in groups
    compact='copies' in rows[0]
    modes=6 if compact else 5 if slots else 4 if history else 3
    assert set(groups)=={(n,m) for n in (64,65,129,257) for m in range(modes)}
    for (n,m),g in groups.items():
        assert [int(r['tick']) for r in g]==list(range(98))
        assert {0,1,n//4,n//4+1}<={int(r['edges']) for r in g}
        for a,b in zip(groups[n,0],g):
            assert all(a[k]==b[k] for k in ('edges','edits','draws','pcg','hash','metadata')),b
            if compact:
                assert a['changed']==b['changed'],b
                if m in (1,2) and int(b['tick'])>=2:
                    assert b['copies']==b['changed'] and int(b['scans'])==(n if b['tick']=='2' else 0),b
            if m:
                count=int(b['edges'])
                sparse=int(b['edits'])>0 and 0<count<=n//4
                assert int(b['sparse'])==int(sparse) and int(b['scans'])<=n
                if sparse: assert 0<int(b['members'])<=min(n//2,4*count+8)
                if slots and m!=4 and int(b['tick'])>=2 and (int(b['tick'])-2)%8 in (3,4):
                    assert int(b['scans'])==0,b
    if history:
        for n in (64,65,129,257):
            def scans(mode):return sum(int(r['scans'])>0 for r in groups[n,mode])
            assert scans(1)==scans(2)<scans(3)
            if slots: assert scans(1)<scans(4)
            journal=5 if compact else 1
            assert sum(int(r['recovered']) for r in groups[n,journal])>0
            if compact:
                assert scans(1)==1<scans(5)
                def writes(mode):return sum(int(r['copies']) for r in groups[n,mode])
                assert writes(1)==writes(2)<writes(5)
            assert all(int(r['recovered'])==0 for r in groups[n,3])
        for m in ((1,3,4,5) if compact else (1,3,4) if slots else (1,3)):
            subset=[r for r in rows if int(r['mode'])==m]
            print('order history',m,'edits',sum(int(r['edits']) for r in subset),
                  'scans',sum(int(r['scans'])>0 for r in subset),
                  'positions',sum(int(r['scans']) for r in subset),
                  'recovered',sum(int(r['recovered']) for r in subset))
    print('changing order traces',len(rows))
    return rows

def verify_order_wrap(path):
    rows=read(path)
    groups=defaultdict(list)
    for r in rows:groups[int(r['size']),int(r['mode'])].append(r)
    assert set(groups)=={(n,m) for n in (64,65,129) for m in range(3)}
    for (n,m),g in groups.items():
        assert [int(r['tick']) for r in g]==list(range(2*n+13))
        for a,b in zip(groups[n,0],g):
            assert all(a[k]==b[k] for k in ('changed','draws','pcg','hash','metadata')),b
            if m==2 and int(b['tick'])>=2:
                assert b['copies']==b['changed'] and int(b['scans'])==(n if b['tick']=='2' else 0),b
    print('order wrap',len(rows))
    return rows

def compare_rc9w(checks):
    prior=base/'RC9WCheck'
    if prefix!='RC9Y' or not prior.is_dir():return
    for name in ('ordered-wires145','branch-wires145','sparse-order145','changing-order145','root-ports145'):
        old=read(prior/(name+'.csv'))
        new=read(checks/(name+'.csv'))
        if name=='changing-order145':
            # Mode 5 repeats the earlier journal algorithm on the same edits.
            journal=[r for r in new if r['mode']=='5']
            original=[r for r in old if r['mode']=='1']
            assert len(journal)==len(original)
            for a,b in zip(original,journal):
                assert all(a[k]==b[k] for k in a if k!='mode'),b
            new=[r for r in new if r['mode']!='5']
        if name=='sparse-order145':
            assert all(int(r['copies'])<=int(r['size']) for r in new)
        keys=[k for k in old[0] if not k.endswith('_us') and k not in ('copies','choices','scans','recovered')]
        assert len(old)==len(new),name
        for a,b in zip(old,new):
            assert all(a[k]==b[k] for k in keys),(name,b)
        print('matched RC9W',name,len(old))

def verify_cold_order():
    # Separate players ensure that neither size benefits from the other's
    # first call. The last block repeats the first size in the same process.
    trials=defaultdict(list)
    reference={}
    for run in sorted(base.glob(prefix+'Cold*')):
        if not run.is_dir():continue
        if not run.name.split('-')[0].endswith(('On','Off')):continue
        assert 'SIM_TEST_OK' in (run/'player.log').read_text(errors='replace'),run
        tag,iteration=run.name[len(prefix+'Cold'):].split('-')
        prime=tag.endswith('On')
        first=int(tag.removesuffix('On' if prime else 'Off'))
        assert first in (64,4097)
        rows=read(run/'cold-order145.csv')
        sizes=[63,first,4097 if first==64 else 64,first]
        expected=[(n,m,t) for n in sizes for m in range(3) for t in range(6)]
        assert [(int(r['size']),int(r['mode']),int(r['tick'])) for r in rows]==expected
        for r in rows:
            key=r['size'],r['tick']
            state=tuple(r[k] for k in ('pcg','draws','hash','metadata'))
            assert reference.setdefault(key,state)==state,(run,key)
        sparse=[r for r in rows if r['size']==str(first) and r['mode']=='2']
        primed=[r for r in rows if float(r['prime_us'])>0]
        assert primed==([sparse[0]] if prime else []),run
        trials[first,prime].append((int(iteration),sparse[0],sparse[2],sparse[8]))
    if not trials:return
    assert set(trials)=={(n,p) for n in (64,4097) for p in (False,True)}
    iterations=sorted(t[0] for t in trials[64,False])
    result=[]
    for (n,prime),group in sorted(trials.items()):
        assert sorted(t[0] for t in group)==iterations
        def mid(i,k):return median(float(t[i][k]) for t in group)
        result.append(dict(size=n,prime=prime,runs=len(group),prime_us=mid(1,'prime_us'),
            initial_tick_us=mid(1,'total_us'),first_us=mid(2,'total_us'),
            index_us=mid(2,'index_us'),permute_us=mid(2,'permute_us'),repeat_us=mid(3,'total_us')))
    save('cold-order',result)
    print('cold order players',sum(map(len,trials.values())))

def compare_rc9q(checks):
    # Compare the recorded workload and visible state. Timing and the amount
    # of order maintenance deliberately change between implementations.
    prior=base/'RC9QCheck'
    if prefix!='RC9T' or not prior.is_dir():return
    for name in ('ordered-wires145','branch-wires145','sparse-order145','changing-order145'):
        old=read(prior/(name+'.csv'))
        new=read(checks/(name+'.csv'))
        keys=[k for k in ('case','size','diamonds','linked','mode','tick','draws','pcg','hash','metadata','edges','edits')
              if k in old[0]]
        def states(rows):return [tuple(r[k] for k in keys) for r in rows if r['mode']!='4']
        assert states(old)==states(new),name
        if name=='changing-order145':
            def index_work(rows,mode):return [(r['scans'],r['recovered']) for r in rows if r['mode']==mode]
            assert index_work(old,'1')==index_work(new,'4')
        print('matched RC9Q',name,len(old))

def verify_root_ports(path):
    rows=read(path)
    groups=defaultdict(list)
    for r in rows:
        groups[int(r['size']),int(r['mode'])].append(r)
    sizes=(63,64,65,129,513,4097)
    assert set(groups)=={(n,m) for n in sizes for m in range(3)}
    for (n,m),g in groups.items():
        assert [int(r['tick']) for r in g]==list(range(56))
        for t,(ref,r) in enumerate(zip(groups[n,0],g)):
            assert all(r[k]==ref[k] for k in ('inputs','outputs','draws','pcg','hash','metadata')),r
            # A reused output ID becomes a new input on ticks 52 and 53.
            width=n+int(t in (52,53))
            stable=r.get('stable_ports')=='True'
            entry=m==2 and (n if stable else width)>=64
            exit_index=m==2 and n>=64
            rebuilds=(2,41) if stable else (2,41,46,53,55)
            assert int(r['builds'])==int((entry or exit_index) and t in rebuilds),r
            if m==0:continue
            fallback=t in (0,39,40) or not stable and t in (44,45,52,54)
            assert int(r['ordered'])==int(fallback),r
            if fallback or t in (1,49):continue
            dense=n==65 and t==2
            inputs=int(r['inputs']) if entry and not dense else width
            output_width=n+int(t==44)
            outputs=int(r['outputs']) if exit_index and not dense else output_width
            assert int(r['samples'])==inputs,r
            assert int(r['writes'])<=inputs+(0 if exit_index else output_width),r
            assert int(r['metadata_ports'])==(0 if t in (35,47) else inputs+outputs),r
    print('root ports',len(rows))
    return groups

def verify_dense_delivery(path):
    groups=defaultdict(list)
    for r in read(path):groups[int(r['size']),int(r['mode'])].append(r)
    assert set(groups)=={(n,m) for n in (8,63,64,129,513,1536) for m in range(3)}
    reuse=prefix!='RC9Z'
    rebuilds=(2,50,66,70,74,78) if reuse else (2,51,67,70)
    for (n,m),g in groups.items():
        assert [int(r['tick']) for r in g]==list(range(81 if reuse else 73))
        for t,(ref,r) in enumerate(zip(groups[n,0],g)):
            assert all(ref[k]==r[k] for k in ('draws','pcg','hash','metadata')),r
            if not m:continue
            local=2<=t<80 and t not in (68,69,72)
            dense=18<=t<=50 or t in (66,73,74,77)
            assert int(r['ordered'])==(n if t in (0,68,69) else 0),r
            assert int(r['passes'])==int(dense),r
            assert int(r['checks'])==(2*n if m==1 and local else 0),r
            peers=n-int(18<=t<50)-int(t in (30,31) or t>=77)
            exits=n-int(t in (20,21,22,23,34,35))
            assert int(r['dense'])==(peers+exits if m==2 and dense else 0),r
            assert int(r['fixed_stamps'])==(peers if m==2 and local and not dense else 0),r
            assert int(r['builds'])==int(m==2 and t in rebuilds),r
            inputs=2+int(t in (26,30,31))
            ports=inputs if m==2 and dense else n+1+(inputs if m==2 else 0)
            assert int(r['ports'])==(ports if local else 0),r
    print('dense delivery',sum(map(len,groups.values())))
    return groups

def verify_dense_pairs(path,reference):
    rows=read(path)
    orders=((1,2,3),(3,2,1),(2,3,1),(1,3,2),(3,1,2),(2,1,3))
    assert len(rows)==len(orders)*3*len(reference)
    groups=defaultdict(list)
    for i,r in enumerate(rows):
        phase,t=divmod(i,len(reference))
        run,pos=divmod(phase,3)
        variant=orders[run][pos]
        assert (int(r['round']),int(r['variant']),int(r['tick']))==(run,variant,t),r
        assert all(reference[t][k]==r[k] for k in ('draws','pcg','hash','metadata')),r
        groups[run,variant].append(r)
    print('dense pairs',len(rows))
    return groups

def compare_rc9y(checks):
    prior=base/'RC9YCheck'
    if prefix not in ('RC9Z','RC9Z2'):return
    assert (checks/'dense-delivery145.csv').is_file()
    if not prior.is_dir():return
    for name in ('ordered-wires145','branch-wires145','sparse-order145','changing-order145','order-wrap145','root-ports145'):
        old=read(prior/(name+'.csv'))
        new=read(checks/(name+'.csv'))
        assert len(old)==len(new),name
        keys=[k for k in old[0] if not k.endswith('_us')]
        for a,b in zip(old,new):
            assert all(a[k]==b[k] for k in keys),(name,b)
        print('matched RC9Y',name,len(old))

def verify_ordered_storage(path, size=None):
    groups=defaultdict(list)
    rows=read(path)
    modes=range(3 if 'mode' in rows[0] else 2)
    for r in rows:
        mode=int(r.get('mode',r['local']=='True'))
        assert (r['local']=='True')==(mode!=0),r
        groups[int(r['size']),mode].append(r)
    sizes=(1,61,62,63,64,129,513,4097) if size is None else (size,)
    assert set(groups)=={(n,m) for n in sizes for m in modes}
    for n,mode in sorted(groups):
        if mode==0:continue
        ref=groups[n,0]
        local=groups[n,mode]
        for g in (ref,local):assert [int(r['tick']) for r in g]==list(range(46))
        capacity=n+2
        for t,(a,b) in enumerate(zip(ref,local)):
            assert all(a[k]==b[k] for k in ('ops','hash','metadata','draws','pcg')),b
            extra=int(2<=t<34 and (t-2)%4!=3)+{34:2,37:70}.get(t,0)
            assert int(b['ops'])==n+2+extra,b
            growth=int(b['growth'])
            moved=int(b['moved'])
            assert growth==int(int(b['ops'])>capacity),b
            if growth:
                capacity=(capacity+capacity//4+63)&~63
            assert int(b['capacity'])==capacity>=int(b['ops']),b
            if 2<=t<34:
                expected=(1,0,0,1 if n==1 or mode==2 else 2)[(t-2)%4]
                if t==2 and 'paged' not in b:expected=n+2
                assert moved==expected,b
            if t in (34,35,36,38):assert moved<={34:2,35:4,36:2,38:140}[t],b
            if t==37 and (not growth or 'paged' in b):assert moved==70,b
            if 'mode' not in b:continue
            changes=sum(int(b[k])-int(local[t-1][k]) for k in ('added','removed')) if t else 0
            assert int(b['retained'])==(changes if mode==2 else 0),b
            if mode==2 and 2<=t<=38:
                inserted=int(b['added'])-int(local[t-1]['added'])
                assert int(b['ordered'])==0 and int(b['executed'])<=3+inserted,b
            if mode==1 and changes:assert int(b['ordered'])==n+extra,b
            if t in (43,44) and 'reason' in b and b['reason']!='disabled':
                assert b['reason']=='interface' and b['ordered']==b['passes']==b['binds']=='0',b
                assert int(b['executed'])<=3,b
            if t==45:assert int(b['executed'])==n+2 and b['ordered']=='0',b
        assert local[-1]['added']==local[-1]['removed']=='81'
    print('ordered storage',sum(map(len,groups.values())))
    return groups

def verify_ordered_timers(path):
    groups=defaultdict(list)
    for r in read(path):groups[int(r['size']),int(r['mode'])].append(r)
    sizes=(4,61,62,63,64,129,513,4097)
    assert set(groups)=={(n,m) for n in sizes for m in range(3)}
    for (n,mode),rows in groups.items():
        assert [int(r['tick']) for r in rows]==list(range(70))
        for t,(ref,r) in enumerate(zip(groups[n,0],rows)):
            assert all(ref[k]==r[k] for k in ('frame','period','changes','deadlines','draws','pcg','hash','metadata')),r
            assert int(r['frame'])==t+(1 if t<60 else 4),r
            edits=int(r['changes'])
            assert int(r['retained'])==(edits if mode==2 else 0),r
            if mode==2 and t:
                assert int(r['ordered'])==0,r
                if t in (7,15):assert int(r['wakes'])==2,r
                if t==11:assert int(r['wakes'])==1,r
                if 18<=t<50:assert int(r['executed'])<=7,r
            if mode!=2 and edits:assert int(r['ordered'])>=n,r
        assert all(int(r['changes'])==1 for r in rows[18:50])
    print('ordered timers',sum(map(len,groups.values())))
    return groups

def verify_edit_groups(path):
    groups=defaultdict(list)
    for r in read(path):
        groups[r['model'],int(r['size']),int(r['round']),int(r['mode'])].append(r)
    assert set(groups)=={(model,n,i,m) for model in ('SimpleDLS','Snapshot')
                         for n in (64,513,4097) for i in range(4) for m in range(3)}
    for (model,n,i,m),rows in groups.items():
        assert [int(r['tick']) for r in rows]==list(range(16))
        for t,(ref,r) in enumerate(zip(groups[model,n,0,0],rows)):
            assert all(r[k]==ref[k] for k in ('children','draws','pcg','hash','metadata')),r
            count=n+(70 if t in range(2,12,2) else int(t in (12,13)))
            assert int(r['children'])==count,r
            if 2<=t<12:
                assert int(r['publications'])==(1 if m==2 else 70),r
                slots=count if m==2 else sum(range(n+1-t%2,n+71-t%2))
                if 'array_bytes' in r:assert int(r['array_bytes'])==8*slots,r
    print('group edits',sum(map(len,groups.values())))
    return groups

def verify_live_definitions(path):
    groups=defaultdict(list)
    for r in read(path):
        groups[r['model'],int(r['size']),int(r['local'])].append(r)
    assert set(groups)=={(model,n,m) for model in ('SimpleDLS','Snapshot')
                         for n in (1,65,1024) for m in range(2)}
    for (model,n,m),rows in groups.items():
        assert [int(r['tick']) for r in rows]==list(range(24))
        for t,(ref,r) in enumerate(zip(groups[model,n,0],rows)):
            assert all(ref[k]==r[k] for k in ('draws','pcg','hash','metadata')),r
            counts=tuple(int(r[k]) for k in ('definitions','instances','edits','removed'))
            if not m or t not in (3,7,11,15,19):assert counts==(0,0,0,0),r
            elif t==19:assert counts==(2,3,2,2*n),r
            else:assert counts==(3,3+2*n,(4 if t in (3,15) else 2)*n,2*n if t==15 else 0),r
    print('live definitions',sum(map(len,groups.values())))
    return groups

def verify_library_deletion(run,reference=None):
    deletions=read(run/'library-deletion145.csv')
    assert [int(r['padding']) for r in deletions]==[0,4096],run
    for r in deletions:
        assert (r['parents'],r['branches'],r['rollback'],r['stale'])==('2','2','True','True'),r
        assert all(float(r[k])>=0 for k in ('ui_us','worker_us','commit_us')),r
        assert r['worker']==str(reference is None),r
        directory=run/('deletion-'+r['padding'])
        if reference is not None:
            baseline=reference/directory.name
            for file in ('Chips/left.json','Chips/right.json','Deleted Chips/leaf.json'):
                assert digest(directory/file)==digest(baseline/file),file
            def settings(root):
                data=json.loads((root/'ProjectDescription.json').read_text(encoding='utf-8-sig'))
                del data['LastSaveTime']
                return data
            assert settings(directory)==settings(baseline),directory
        if 'json_bytes' in r:
            files=[directory/'ProjectDescription.json']+[directory/'Chips'/(n+'.json') for n in ('left','right')]
            assert sum(p.stat().st_size for p in files)==int(r['json_bytes']),r
            assert int(r['worker_bytes'])==-1 or int(r['worker_bytes'])>0,r
        assert (directory/'Deleted Chips'/'leaf.json').is_file(),directory
        assert not (directory/'Chips'/'leaf.json').exists() and not list(directory.rglob('*.tmp*')),directory
    print('library deletions',len(deletions),'background',sum(r['worker']=='True' for r in deletions))

def verify_paused_edits(run):
    path=run/'paused-hierarchy145.csv'
    if not path.exists():return
    rows=read(path)
    models=('SimpleDLS','Snapshot')
    assert len(rows)==24,path
    for model in models:
        for n in (0,64,4096):
            sample=[r for r in rows if r['model']==model and int(r['padding'])==n]
            assert [r['action'] for r in sample]==['insert','remove','insert','retire'],sample
            for r,add,drop in zip(sample,(1,0,1,0),(0,1,0,4)):
                assert (int(r['inserted']),int(r['removed']))==(add,drop),r
                assert int(r['reused_ops'])==n+(3 if drop==4 else 6),r
                assert int(r['visited_owners'])==(1 if drop==4 else 2),r
                assert int(r['rank_moves'])<=(0 if model=='Snapshot' else 1+drop),r
                if 'placement_checks' in r:assert int(r['placement_checks'])<=6,r
    phases=read(run/'edit-phases145.csv')
    assert [r['model'] for r in phases]==list(models),run
    for r in phases:
        assert (r['batches'],r['input_frames'])==('2','1'),r
        assert all(float(r[k])>=0 for k in ('ui_us','worker_us','commit_us','view_us')),r
    print('paused edits',len(rows),'phase samples',len(phases))
    if (run/'dependency-worker145.csv').exists():
        workers=read(run/'dependency-worker145.csv')
        assert [(r['model'],int(r['padding'])) for r in workers]==[(m,n) for m in models for n in (0,4096)]
        for r in workers:
            assert (r['placements'],r['removed'],r['revision_delta'])==('2','2','1'),r
            assert all(float(r[k])>=0 for k in ('ui_us','worker_us','commit_us')),r
        print('dependency worker',len(workers))
    if (run/'library-deletion145.csv').exists():verify_library_deletion(run)
    if (run/'mixed-wire-updates145.csv').exists():
        mixed=read(run/'mixed-wire-updates145.csv')
        assert [int(r['size']) for r in mixed]==[17,17,129,129,4097,4097],run
        for managed,auto in zip(mixed[::2],mixed[1::2]):
            assert (managed['burst'],managed['edits'],managed['overflow_slots'])==('False','136','17'),managed
            assert all(managed[k]==auto[k] for k in managed if k!='burst'),auto
        print('mixed route updates',len(mixed),'Burst',sum(r['burst']=='True' for r in mixed))
    for name,key,sizes in [('mixed-sections','base_ranks',(4,62,63,64,65,4096)),
                           ('nested-branches','padding',(0,129,4096))]:
        path=run/(name+'145.csv')
        if not path.exists():continue
        rows=read(path)
        assert [int(r[key]) for r in rows]==[n for n in sizes for _ in range(2)],path
        for managed,auto in zip(rows[::2],rows[1::2]):
            assert (managed['burst'],managed['ordered'])==('False','0'),managed
            assert all(managed[k]==auto[k] for k in managed if k!='burst'),auto
            if name=='mixed-sections':
                assert (managed['edits'],managed['appended'],managed['links'])==('300','73','40'),managed
            else:
                assert (managed['sections'],managed['wires'],managed['checks'])==('4','8','1'),managed
                assert int(managed['permutations'])>0,managed
        print(name,len(rows),'Burst',sum(r['burst']=='True' for r in rows))

def compare_ordered_wires(checks):
    runs=[checks]+sorted(base.glob(prefix+'Repeat[0-9]*'))
    summaries=[]
    branches=[]
    sparse=[]
    ports=[]
    changing=[]
    delivery=[]
    paired=[]
    storage=[]
    timers=[]
    batches=[]
    definitions=[]
    alternate=(checks/'live-reverse145.csv').exists()
    def verify_reverse(run,reference):
        path=run/'live-reverse145.csv'
        groups=verify_live_definitions(path)
        assert read(path)[0]['local']=='1' and read(run/'live-definitions145.csv')[0]['local']=='0',path
        for key,rows in groups.items():
            for row,ref in zip(rows,reference[key]):
                assert all(row[k]==ref[k] for k in ref if not k.endswith('_us')),row
        return groups
    for run in runs:
        assert 'SIM_TEST_OK' in (run/'player.log').read_text(errors='replace'),run
        path=run/'ordered-wires145.csv'
        summaries.append(verify_ordered_wires(path))
        trace=[tuple(v for k,v in r.items() if k not in ('apply_us','total_us')) for r in read(path)]
        if (checks/'branch-wires145.csv').exists():
            groups=verify_branches(run/'branch-wires145.csv')
            branches.append(groups)
            trace.extend(tuple(v for k,v in r.items() if k not in ('apply_us','total_us'))
                         for key in sorted(groups) for r in groups[key])
        if (checks/'sparse-order145.csv').exists():
            groups=verify_sparse_order(run/'sparse-order145.csv')
            sparse.append(groups)
            trace.extend(tuple(v for k,v in r.items() if k not in ('apply_us','total_us'))
                         for key in sorted(groups) for r in groups[key])
        if (checks/'changing-order145.csv').exists():
            rows=verify_changing_order(run/'changing-order145.csv')
            if 'copies' in rows[0]:changing.append(rows)
            trace.extend(tuple(v for k,v in r.items() if k!='total_us') for r in rows)
        if (checks/'order-wrap145.csv').exists():
            trace.extend(tuple(r.values()) for r in verify_order_wrap(run/'order-wrap145.csv'))
        if (checks/'root-ports145.csv').exists():
            groups=verify_root_ports(run/'root-ports145.csv')
            ports.append(groups)
            trace.extend(tuple(v for k,v in r.items() if k not in ('apply_us','total_us'))
                         for key in sorted(groups) for r in groups[key])
        if (checks/'dense-delivery145.csv').exists():
            groups=verify_dense_delivery(run/'dense-delivery145.csv')
            delivery.append(groups)
            trace.extend(tuple(v for k,v in r.items() if k!='total_us')
                         for key in sorted(groups) for r in groups[key])
            if (checks/'dense-pairs145.csv').exists():
                pairs=verify_dense_pairs(run/'dense-pairs145.csv',groups[1536,0])
                paired.append(pairs)
                trace.extend(tuple(v for k,v in r.items() if k!='total_us')
                             for key in sorted(pairs) for r in pairs[key])
        if (checks/'ordered-storage145.csv').exists():
            groups=verify_ordered_storage(run/'ordered-storage145.csv')
            storage.append(groups)
            trace.extend(tuple(v for k,v in r.items() if not k.endswith('_us'))
                         for key in sorted(groups) for r in groups[key])
        if (checks/'ordered-timers145.csv').exists():
            groups=verify_ordered_timers(run/'ordered-timers145.csv')
            timers.append(groups)
            trace.extend(tuple(v for k,v in r.items() if not k.endswith('_us'))
                         for key in sorted(groups) for r in groups[key])
        if (checks/'groups145.csv').exists():
            groups=verify_edit_groups(run/'groups145.csv')
            batches.append(groups)
            trace.extend(tuple(v for k,v in r.items() if not k.endswith('_us') and k!='allocated_bytes')
                         for key in sorted(groups) for r in groups[key])
        if (checks/'live-definitions145.csv').exists():
            groups=verify_live_definitions(run/'live-definitions145.csv')
            definitions.append(groups)
            if alternate:definitions.append(verify_reverse(run,groups))
            trace.extend(tuple(v for k,v in r.items() if not k.endswith('_us'))
                         for key in sorted(groups) for r in groups[key])
        if run==checks: reference=trace
        else: assert trace==reference,run
    save('ordered-wires',summaries[0])
    if definitions:
        edits=base/(prefix+'Edits')
        for run in runs:verify_paused_edits(run)
        sync=base/(prefix+'Sync')
        if (checks/'library-deletion145.csv').exists() and sync.is_dir():
            assert 'SIM_TEST_OK' in (sync/'player.log').read_text(errors='replace'),sync
            verify_library_deletion(sync,checks)
        if edits.is_dir():
            verify_paused_edits(edits)
            assert 'SIM_TEST_OK' in (edits/'player.log').read_text(errors='replace'),edits
            extra=verify_live_definitions(edits/'live-definitions145.csv')
            if alternate:verify_reverse(edits,extra)
            for key,rows in extra.items():
                for row,ref in zip(rows,definitions[0][key]):
                    assert all(row[k]==ref[k] for k in ref if not k.endswith('_us')),row
        result=[]
        for key in sorted(definitions[0]):
            model,n,m=key
            for t in (3,7,11,15,19):
                rows=[run[key][t] for run in definitions]
                result.append(dict(model=model,size=n,local=m,tick=t,runs=len(rows),
                    **{k:rows[0][k] for k in ('definitions','instances','edits','removed')},
                    **{k:median(float(r[k]) for r in rows) for k in ('apply_us','total_us')}))
        save('live-definitions',result)
    if storage:
        result=[]
        for n,mode in sorted(storage[0]):
            if mode==0:continue
            phases=[('insert',6),('remove',9),('one-driver',39),('conflict',40),
                    ('one-again',41),('disconnect',42),('add-output',43),
                    ('remove-output',44),('forced-refresh',45)]
            for phase,start in phases:
                samples=[g[n,mode][start:34:4] if start<39 else [g[n,mode][start]] for g in storage]
                def typical(k):return round(median(median(float(r[k]) for r in group) for group in samples),3)
                result.append(dict(size=n,phase=phase,runs=len(samples),samples=len(samples[0]),
                    capacity=samples[0][0]['capacity'],max_moved=max(int(r['moved']) for r in samples[0]),
                    apply_us=typical('apply_us'),total_us=typical('total_us'),
                    step_us=round(median(median(float(r['total_us'])-float(r['apply_us']) for r in group)
                                         for group in samples),3)))
                if 'mode' in samples[0][0]:
                    result[-1].update(mode=mode,max_ordered=max(int(r['ordered']) for r in samples[0]),
                                      max_executed=max(int(r['executed']) for r in samples[0]))
        save('ordered-storage',result)
    if timers:
        result=[]
        for n,m in sorted(timers[0]):
            for phase,start in [('insert',18),('remove',19)]:
                samples=[g[n,m][start:50:2] for g in timers]
                def typical(k):return round(median(median(float(r[k]) for r in group) for group in samples),3)
                result.append(dict(size=n,mode=m,phase=phase,runs=len(samples),samples=len(samples[0]),
                    max_ordered=max(int(r['ordered']) for r in samples[0]),
                    max_executed=max(int(r['executed']) for r in samples[0]),
                    wakes=sum(int(r['wakes']) for r in samples[0]),
                    apply_us=typical('apply_us'),total_us=typical('total_us')))
        save('ordered-timers',result)
    if batches:
        result=[]
        for model,n,i,m in sorted(batches[0]):
            if i!=0:continue
            for phase,start in [('insert',4),('remove',5)]:
                samples=[[g[model,n,j,m][t] for j in range(4) for t in range(start,12,2)] for g in batches]
                def typical(k):return round(median(median(float(r[k]) for r in group) for group in samples),3)
                result.append(dict(model=model,size=n,mode=m,phase=phase,runs=len(samples),samples=len(samples[0]),
                    publications=samples[0][0]['publications'],array_bytes=samples[0][0].get('array_bytes',''),
                    apply_us=typical('apply_us'),total_us=typical('total_us')))
        save('groups',result)
    if delivery:
        result=[]
        for n,m in sorted(delivery[0]):
            for phase,first,ticks in [('fixed',2,range(4,18)),('dense',18,range(19,50)),('restored',51,range(52,66))]:
                samples=[[g[n,m][t] for t in ticks] for g in delivery]
                times=[[float(r['total_us']) for r in sample] for sample in samples]
                result.append(dict(size=n,mode=m,phase=phase,runs=len(samples),ticks=len(ticks),
                    first_us=median(float(g[n,m][first]['total_us']) for g in delivery),
                    p50_us=median(map(median,times)),p95_us=median(pct(t,95) for t in times),
                    **{'max_'+k:max(int(r[k]) for r in samples[0])
                       for k in ('checks','dense','fixed_stamps','ports')}))
        save('dense-delivery',result)
    if paired:
        result=[]
        for variant in (1,2,3):
            trials=[rows for run in paired for (_,v),rows in run.items() if v==variant]
            times=[[float(r['total_us']) for r in rows[19:50]] for rows in trials]
            result.append(dict(variant=variant,trials=len(trials),ticks=len(times[0]),
                first_us=median(float(rows[2]['total_us']) for rows in trials),
                dense_p50_us=median(map(median,times)),
                dense_p95_us=median(pct(t,95) for t in times)))
        save('dense-pairs',result)
    if changing:
        result=[]
        for m in (1,2,3,4,5):
            samples=[[r for r in run if int(r['mode'])==m and int(r['tick'])>=2] for run in changing]
            times=[[float(r['total_us']) for r in sample] for sample in samples]
            result.append(dict(mode=m,runs=len(samples),ticks=len(times[0]),
                full_scans=sum(int(r['scans'])>0 for r in samples[0]),
                p50_us=median(map(median,times)),p95_us=median(pct(t,95) for t in times),
                **{k:sum(int(r[k]) for r in samples[0]) for k in ('edits','copies','changed','scans','recovered')}))
        save('changing-order',result)
    if ports:
        result=[]
        for n,m in sorted(ports[0]):
            samples=[g[n,m][4:34] for g in ports]
            times=[[float(r['total_us']) for r in sample] for sample in samples]
            result.append(dict(size=n,mode=m,runs=len(samples),samples=len(times[0]),
                first_us=median(float(g[n,m][2]['total_us']) for g in ports),
                first_remove_us=median(float(g[n,m][3]['total_us']) for g in ports),
                p50_us=median(map(median,times)),p95_us=median(pct(t,95) for t in times),
                post_batch_us=median(median(float(r['total_us']) for r in g[n,m][50:52]) for g in ports),
                **{'max_'+k:max(int(r[k]) for r in samples[0])
                   for k in ('samples','writes','metadata_ports')}))
        save('root-ports',result)
    if branches:
        result=[]
        for n,m in sorted(branches[0]):
            for change,offset in [('replace',0),('port',1)]:
                samples=[g[n,m][4+offset:34:2] for g in branches]
                times=[[float(r['total_us']) for r in sample] for sample in samples]
                result.append(dict(chips=n*4,mode=m,change=change,runs=len(runs),samples=len(times[0]),
                    apply_us=median(median(float(r['apply_us']) for r in group) for group in samples),
                    p50_us=median(map(median,times)),p95_us=median(pct(t,95) for t in times),
                    max_ops=max(int(r['ops']) for r in samples[0])))
        save('branch-wires',result)
    if sparse:
        result=[]
        for link,n,m in sorted(sparse[0]):
            samples=[g[link,n,m][4:34] for g in sparse]
            times=[[float(r['total_us']) for r in sample] for sample in samples]
            result.append(dict(linked=link,size=n,mode=m,runs=len(samples),samples=len(times[0]),
                first_us=median(float(g[link,n,m][2]['total_us']) for g in sparse),
                apply_us=median(median(float(r['apply_us']) for r in group) for group in samples),
                p50_us=median(map(median,times)),p95_us=median(pct(t,95) for t in times),
                **{'max_'+k:max(int(r[k]) for r in samples[0])
                   for k in ('choices','members','scans','copies','ops')}))
        save('sparse-order',result)
    if len(runs)>1:
        result=[]
        for group in zip(*summaries):
            row=group[0].copy()
            row['runs']=len(group)
            for k in ('first_us','apply_us','p50_us','p95_us','propagated_us','break_restore_us'):
                if row[k] is not None: row[k]=median(r[k] for r in group)
            row['min_p50_us']=min(r['p50_us'] for r in group)
            row['max_p50_us']=max(r['p50_us'] for r in group)
            result.append(row)
        save('ordered-wires-repeated',result)

def verify():
    verify_cold_order()
    stage='Routing' if prefix=='RC4' else prefix
    checks=base/(stage+'Check')
    audit=base/(stage+'Audit')
    compare_rc9q(checks)
    compare_rc9w(checks)
    compare_rc9y(checks)
    for d in [audit,checks,base/(stage+'14')]:
        assert 'SIM_TEST_OK' in (d/'player.log').read_text(errors='replace'),d
    for trace in ['07.trace','07-snapshot.trace']:
        assert digest(audit/trace)==digest(base.parent/'V145-Release/AuditRC3'/trace)
        print(trace,len((audit/trace).read_text().splitlines()))
    for p in ['previous','release','archive']:
        rows=(base.parent/'V145-Release'/(p+'.sha256')).read_text(encoding='utf-8-sig').splitlines()
        for line in rows:
            h,f=line.split('  ',1)
            assert digest(repo/f)==h.lower(),f
        print('preserved',p,len(rows))
    if (base/'RC5-release.sha256').exists():
        prior=(base/'RC5-release.sha256').read_text(encoding='utf-8-sig').splitlines()
        for line in prior:
            h,f=line.split('  ',1)
            assert digest(repo/f)==h.lower(),f
        print('preserved RC5',len(prior))
    if (checks/'lut-slots145.csv').exists():
        if (base/'RC7-release.sha256').exists() and prefix!='RC7':
            prior=(base/'RC7-release.sha256').read_text(encoding='utf-8-sig').splitlines()
            for line in prior:
                h,f=line.split('  ',1)
                assert digest(repo/f)==h.lower(),f
            print('preserved RC7',len(prior))
        slots=read(checks/'lut-slots145.csv')
        ref={int(r['tick']):r for r in slots if r['trial']=='0'}
        assert {(int(r['trial']),int(r['tick'])) for r in slots}=={(i,t) for i in range(4) for t in range(129)}
        assert len(slots)==516
        for r in slots:
            t=int(r['tick'])
            assert ref[t]['hash']==r['hash']
            if t>=81 or r['trial']!='3': assert ref[t]['inner']==r['inner']
            if t<81 and r['trial']!='0':
                assert r['slots']=='True' and (int(r['bindings']),int(r['routes']))==(2,13)
            if t>=81:assert r['slots']=='False'
        rows=read(checks/'drivers145.csv')
        assert len(rows)==4*4*193
        edits=[]
        for n in (0,63,129,4096):
            groups=defaultdict(list)
            for r in rows:
                if int(r['padding'])==n:groups[r['indexed'],r['local']].append(r)
            assert len(groups)==4
            def trace(g):return [(int(a['tick']),a['pcg'],a['hash']) for a in g]
            ref=trace(groups['False','False'])
            assert [t for t,_,_ in ref]==list(range(193))
            for (indexed,local),g in groups.items():
                assert trace(g)==ref
                if local=='False':continue
                assert tuple(int(g[-1][key]) for key in ['adds','updates','removes'])==(36,48,36)
                for kind,delta in [('insert',2),('update',3),('remove',12)]:
                    # One driver change per measurement. Exclude the first cycle.
                    us=[float(r['edit_us']) for r in g if int(r['tick'])>=16 and int(r['tick'])%16==delta]
                    assert len(us)==11
                    edits.append(dict(padding=n,indexed=indexed,change=kind,n=len(us),p50_us=median(us),p95_us=pct(us,95)))
        save('drivers',edits)
        print('driver traces',len(rows),'LUT samples',len(slots))
    if (checks/'resolver-slots145.csv').exists():
        rows=read(checks/'resolver-slots145.csv')
        assert len(rows)==3*4*129
        slots=[]
        for n in (0,64,1024):
            groups=defaultdict(list)
            for r in rows:
                if int(r['conflicts'])==n: groups[r['indexed'],r['local']].append(r)
            assert len(groups)==4
            reference=groups['False','False']
            for (indexed,local),g in groups.items():
                assert [int(r['tick']) for r in g]==list(range(129))
                assert all((a['hash'],a['pcg'])==(b['hash'],b['pcg']) for a,b in zip(g,reference))
                if local=='False':continue
                assert all(int(r['replacements'])==0 for r in g)
                assert all(0<int(r['writes'])<=14 for r in g if int(r['edits']))
                for name,phase in [('remove',1),('insert',2),('update',3),('reuse',5)]:
                    samples=[r for r in g if int(r['tick'])>=8 and int(r['tick'])%8==phase]
                    assert len(samples)==15
                    us=[float(r['edit_us']) for r in samples]
                    slots.append(dict(conflicts=n,indexed=indexed,change=name,n=len(us),
                        max_last_writes=max(int(r['writes']) for r in samples),
                        p50_us=median(us),p95_us=pct(us,95)))
        save('resolver-slots',slots)
        print('resolver slot traces',len(rows))
    if (checks/'rerank145.csv').exists():
        if (base/'RC6-release.sha256').exists():
            prior=(base/'RC6-release.sha256').read_text(encoding='utf-8-sig').splitlines()
            for line in prior:
                h,f=line.split('  ',1)
                assert digest(repo/f)==h.lower(),f
            print('preserved RC6',len(prior))
        routes=read(checks/'rerank145.csv')
        reorders=[]
        for n in (0,63,129,4096):
            selected=[r for r in routes if int(r['padding'])==n]
            full=[r for r in selected if r['local']=='False']
            local=[r for r in selected if r['local']=='True']
            assert len(full)==len(local)==16
            for a,b in zip(full,local):
                assert (a['tick'],a['hash'])==(b['tick'],b['hash'])
                assert int(b['visits'])==int(b['last_ranks'])==4
            assert int(local[-1]['reorders'])==48
            us=[float(r['edit_us']) for r in local[1:]]
            reorders.append(dict(padding=n,count=len(us),median_us=median(us),p95_us=pct(us,95)))
        save('rerank',reorders)
        rows=read(checks/'rerank-conflict145.csv')
        assert len(rows)==4*257
        reference={r['tick']:(r['pcg'],r['hash']) for r in rows if r['indexed']==r['local']=='False'}
        for r in rows:
            assert reference[r['tick']]==(r['pcg'],r['hash'])
            if r['local']=='True' and int(r['tick'])>=3:
                assert int(r['resolvers'])==2 and int(r['reorders'])==1
        rows=read(checks/'feedback145.csv')
        assert len(rows)==20
        for a,b in zip(rows[::2],rows[1::2]):
            assert all(a[k]==b[k] for k in ('size','kind','ticks','hash'))
            assert int(a['steps'])==0 and int(b['steps'])>=int(b['calls'])>0
    for name in ['direct145','feedback145','layout145','sections145','sparse145']:
        assert read(checks/(name+'.csv'))
    if (checks/'graph145.csv').exists():
        timing=defaultdict(dict)
        for r in read(checks/'cost145.csv'):
            timing[int(r['round'])][r['local']]=r
        assert len(timing)==7
        costs=[]
        for trial,group in sorted(timing.items()):
            assert len(group)==2 and group['False']['hash']==group['True']['hash']
            def nanos(mode):
                r=group[mode]
                return int(r['elapsed'])*1e9/int(r['frequency'])/int(r['ticks'])
            costs.append(dict(trial=trial,per_rank_ns=round(nanos('False'),2),per_leaf_ns=round(nanos('True'),2),
                              speedup=round(nanos('False')/nanos('True'),4)))
        save('tree',costs)
    grouped=defaultdict(list)
    for r in read(checks/'sparse145.csv'):
        n=int(r['size'])
        if r['indexed']=='True': assert int(r['visits'])==0
        else: assert int(r['visits'])==n*int(r['ticks'])
        grouped[r['model'],n,r['indexed']].append(float(r['ns_per_tick']))
    rows=[]
    for (m,n,k),a in grouped.items():
        if k!='False':continue
        b=grouped[m,n,'True']
        rows.append(dict(model=m,size=n,scan_ns=round(median(a),2),index_ns=round(median(b),2),speedup=round(median(a)/median(b),3)))
    save('buses',rows)
    edits=defaultdict(list)
    pairs={}
    for r in read(checks/'sections145.csv'):
        k=(r['model'],r['size'],r['tick'])
        if r['local']=='False':pairs[k]=r['hash']
        else: assert r['hash']==pairs[k] and int(r['reused'])>0
        edits[k[0],k[1],r['local']].append(float(r['edit_us']))
    save('edits',[dict(model=m,size=n,local=k,samples=len(a),median_us=round(median(a),3),p95_us=pct(a,95)) for (m,n,k),a in edits.items()])
    if (checks/'ordered-wires145.csv').exists():
        compare_ordered_wires(checks)
    if (checks/'pages145.csv').exists():
        rows=read(checks/'pages145.csv')
        assert len(rows)==162
        for local in ('False','True'):
            g=[r for r in rows if r['local']==local]
            assert [int(r['tick']) for r in g]==list(range(81))
            if local=='False':
                reference=g
                continue
            assert all((a['ops'],a['pcg'],a['hash'])==(b['ops'],b['pcg'],b['hash']) for a,b in zip(g,reference))
            assert [int(g[t]['capacity']) for t in (1,3,5)]==[64,128,256]
            assert all(int(r['generation'])==2 for r in g[9:])
            assert (g[-1]['added'],g[-1]['removed'])==('134','133')
        detached=read(checks/'sections145.csv')
        for name in ('sections','sections-saved'):
            path=checks/(name+'145.csv')
            if not path.exists():continue
            samples=read(path)
            assert len(samples)==len(detached)==264
            assert all(a[k]==b[k] for a,b in zip(samples,detached)
                       for k in ('model','size','local','tick','ops','hash'))
            phases=defaultdict(list)
            for r in samples:
                if r['local']!='True':continue
                if r['model']=='Snapshot':assert int(r['touched'])==6
                kind={3:'insert',13:'remove'}[int(r['tick'])%20]
                phases[r['model'],int(r['size']),kind].append(r)
            assert len(phases)==12
            output=[]
            for (model,size,kind),g in phases.items():
                assert len(g)==11
                apply=[float(r['apply_us']) for r in g]
                total=[float(r['edit_us']) for r in g]
                assert all(a<=b for a,b in zip(apply,total))
                output.append(dict(model=model,size=size,change=kind,samples=len(g),apply_us=median(apply),
                    step_us=round(median(b-a for a,b in zip(apply,total)),2),
                    total_us=median(total),total_p95_us=pct(total,95)))
            save(name,output)
        print('section growth and reuse',len(rows))
    if (checks/'section-conflicts145.csv').exists():
        rows=read(checks/'section-conflicts145.csv')
        assert len(rows)==4*97
        for indexed in ('False','True'):
            for local in ('False','True'):
                g=[r for r in rows if (r['indexed'],r['local'])==(indexed,local)]
                assert [int(r['tick']) for r in g]==list(range(97))
                trace=[(r['pcg'],r['hash'],r['ops']) for r in g]
                if indexed==local=='False':reference=trace
                else:assert trace==reference
                if local=='True':assert (g[-1]['added'],g[-1]['removed'])==('24','24')
        print('nested conflict traces',len(rows))
    if (checks/'graph145.csv').exists():
        rows=read(checks/'graph145.csv')
        summary=[]
        for n in (64,4096,65536):
            group=[r for r in rows if int(r['vertices'])==n]
            assert len(group)==35 and all([int(r[k]) for k in ('visited','changed','private_rows','private_labels')]==[4,2,2,1] for r in group)
            times=[float(r['edit_us']) for r in group if int(r['trial'])>=5]
            summary.append(dict(vertices=n,samples=len(times),median_us=median(times),p95_us=pct(times,95)))
        save('graph',summary)
        mods=read(checks/'extensions145.csv')
        assert len({(r['model'],r['contract'],r['path'],r['opening']) for r in mods})==80
        assert all((int(r['ticks']),int(r['calls']),int(r['fault_calls']),int(r['blocked_retries']))==(276,552,1,2) for r in mods)
        for name,trials,count in [('region145',2,96),('islands145',4,128)]:
            rows=read(checks/(name+'.csv'))
            assert len(rows)==trials*count*(2 if name=='region145' else 1)
            reference={(r['model'],r['tick']):r['hash'] for r in rows if r['trial']=='0'}
            assert all(r['hash']==reference[r['model'],r['tick']] for r in rows)
def openings():
    out=[]
    for name in ['cold-opening','cold-reopen','opening','reopen']:
        runs=[read(d/(name+'.csv'))[0] for d in base.glob(prefix+'-Open-*') if (d/(name+'.csv')).exists()]
        if not runs:continue
        assert len(runs)==7
        fields=['first_update_ms','ready_ms','compile_ms','bind_ms','plan_ms','step_published_ms','echo_ms']
        if 'cache_read_bytes' in runs[0]:
            fields+=['accepted_ms','first_publication_ms','sim_chips','sim_pins','instance_bindings',
                     'route_bindings','cache_read_bytes','managed_bytes','working_set_bytes']
            assert all(float(r['first_publication_ms'])>=float(r['ready_ms']) and int(r['discarded'])==0 for r in runs)
            if name.endswith('reopen'):
                assert all(int(r['reused_graphs'])==1 and int(r['cache_read_bytes'])==0 for r in runs)
            if name=='opening':
                assert all(int(r['cache_read_bytes'])>0 and int(r['binary_hits'])>0 for r in runs)
            if name=='reopen':
                sizes=[]
                for d in base.glob(prefix+'-Open-*'):
                    project=d/'scratch/Projects/32-bit Computer'
                    files=[p for sub in ['Compiled','LUT'] for p in (project/sub).rglob('*') if p.is_file()]
                    sizes.append(sum(p.stat().st_size for p in files))
                assert min(sizes)>0
                out.append(dict(stage=name,metric='cache_bytes',median=median(sizes),p95=pct(sizes,95)))
        for field in fields:
            a=[float(r[field]) for r in runs]
            out.append(dict(stage=name,metric=field,median=median(a),p95=pct(a,95)))
    save('openings',out)
def frames():
    rows=[]
    pauses=[]
    for d in sorted([*base.glob(prefix+'-Window-*'),base/(prefix+'-Long')]):
        if not (d/'player.log').exists() or 'FRAME_TEST_OK' not in (d/'player.log').read_text(errors='replace'):continue
        raw=read(d/'frames.csv')
        pauses.extend(dict(run=d.name,**r) for r in raw if r['phase']=='Unlimited' and float(r['interval_ms'])>100)
        data=[r for r in raw if r['phase']=='Unlimited' and float(r['elapsed_s'])>=10]
        assert all(int(a['tick'])<=int(b['tick']) and int(a['frame'])+1==int(b['frame']) for a,b in zip(data,data[1:]))
        assert all(int(a['published'])<=int(a['tick']) for a in data)
        seconds=float(data[-1]['elapsed_s'])-float(data[0]['elapsed_s'])
        ms=[float(r['interval_ms']) for r in data[1:]]
        assert seconds>=(1799 if d.name.endswith('Long') else 59)
        fps=(int(data[-1]['rendered'])-int(data[0]['rendered']))/seconds
        worst=max(data[1:],key=lambda r:float(r['interval_ms']))
        rows.append(dict(run=d.name,seconds=round(seconds,3),fps=round(fps,3),p95_ms=pct(ms,95),p99_ms=pct(ms,99),
            max_ms=max(ms),over100=sum(t>100 for t in ms),worst_wait=worst['lock_wait_ms'],worst_update=worst['update_ms'],worst_outside=worst['outside_update_ms']))
        print(rows[-1])
    save('frames',rows)
    save('frame-outliers',pauses)
def div():
    reference=base.parent/'V145-Release/FinalDiv'
    output=[]
    for case in ['Div','DivScan']:
        d=base/(prefix+case)
        if not d.is_dir():continue
        assert 'SIM_TEST_OK' in (d/'player.log').read_text(errors='replace')
        assert digest(d/'views.csv')==digest(reference/'views.csv')
        old=read(reference/'cost.csv')
        rows=read(d/'cost.csv')
        assert len(old)==len(rows)==12
        for a,b in zip(old,rows):
            assert all(a[k]==b[k] for k in ['load','ticks','rep','hash']), (d,a,b)
        for load in ['random','max','oneBit','idle']:
            data=[r for r in rows if r['load']==load]
            output.append(dict(case=case,load=load,tps=round(median(int(r['ticks'])*1000/float(r['wall_ms']) for r in data)),
                median_kernel_ms=median(float(r['kernel_ms']) for r in data)))
    save('div',output)
if __name__=='__main__':
    if '--open-only' not in sys.argv:verify()
    openings()
    frames()
    div()
