"""Validate every process before exporting the speed and timing samples."""
import csv
from statistics import median
import sys
from routes import HERE,directory


def read(tag,build):
    d=directory(tag)
    for f in ('machine.txt','inputs.sha256'):
        assert (d/f).read_bytes()==(directory('Warm')/f).read_bytes(),(tag,f)
    assert (d/'player.sha256').read_bytes()==(directory(build)/'player.sha256').read_bytes()
    assert (d/'exit.txt').read_text()=='0' and 'SIM_TEST_OK' in (d/'player.log').read_text()
    with (d/'routes.csv').open(encoding='utf-8-sig') as stream:
        values=list(csv.DictReader(stream))
    assert [r['timed'] for r in values]==['False','True']
    for r,pcg in zip(values,('1504377786','283658470')):
        assert r['hash']=='a9e7e5dc18a2a994' and r['pcg']==pcg
        assert int(r['ticks'])==98304 and int(r['hz'])==10000000
        assert int(r['links'])==19922944 and int(r['bypass'])==15728640
        assert int(r['executed'])==3973120
    return [dict(tag=tag,**r) for r in values]


def save(name,rows):
    directory(name)
    with (HERE/(name+'.tsv')).open('x',encoding='utf8',newline='') as stream:
        w=csv.DictWriter(stream,fieldnames=rows[0],delimiter='\t',lineterminator='\n')
        w.writeheader()
        w.writerows(rows)


def pairs(tag,a,b,count):
    data=[]
    for i in range(1,int(count)+1):
        first=read(f'{tag}{i}A',a)
        second=read(f'{tag}{i}B',b)
        for left,right in zip(first,second):
            for key in ('forks','feedback','hash','pcg'):
                assert left[key]==right[key],key
        data+=first+second
    for field in ('elapsed','p95','repeat95','build','first','managed'):
        side=1 if field in ('p95','repeat95') else 0
        x=[float(r[field]) for r in data[side::4]]
        y=[float(r[field]) for r in data[side+2::4]]
        ratio=[v/u for u,v in zip(x,y)]
        print(field,median(x),median(y),median(u-v for u,v in zip(x,y)),
              *[round(f,6) for f in (median(ratio),min(ratio),max(ratio),median(ratio[::2]),
                                      median(ratio[1::2]))],sum(v<1 for v in ratio))
    save(tag,data)


def diagnostics():
    def records(tag,name):
        with (directory(tag)/(name+'.csv')).open(encoding='utf-8-sig') as stream:
            return list(csv.DictReader(stream))
    profile=[]
    for tag,player in [('Probe','AP'),('Mapped','FP')]:
        read(tag,player)
        row,=records(tag,'trace')
        profile.append(dict(tag=tag,**row))
    a,b=profile
    assert all(a[k]==b[k] for k in ('copies','calls','boundaries','deferred','through','forks'))
    assert int(a['marks'])-int(b['marks'])==int(a['duplicates'])-int(b['duplicates'])==int(b['saved'])>0
    assert int(b['edges'])>0
    for k in b:
        a.setdefault(k,'')
    actions=[]
    requests=[]
    reference=None
    for tag in ('MaskOff','MaskOn'):
        read(tag,'Mask')
        masks=sorted(records(tag,'masks'),key=lambda row:(int(row['leaf']),row['mask']))
        assert masks and (reference is None or masks==reference)
        reference=masks
        row,=records(tag,'requests')
        requests.append(dict(tag=tag,**row))
        edits=records(tag,'edits')
        assert len(edits)==34
        actions.extend(dict(tag=tag,**r) for r in edits)
        apply=[int(r['apply'])/10 for r in edits[3:]]
        first=[int(r['first'])/10 for r in edits[3:]]
        total=[u+v for u,v in zip(apply,first)]
        print(tag,median(apply),median(first),median(total),sorted(total)[29])
    for left,right in zip(actions[:34],actions[34:]):
        assert all(left[k]==right[k] for k in ('trial','hash','pcg'))
    for i,r in enumerate(requests):
        assert sum(int(r[k]) for k in r if k!='tag')==int(profile[i]['marks'])
        assert int(r['next_duplicate'])+int(r['next_new'])==int(profile[i]['deferred'])
        assert int(r['current_duplicate'])+int(r['next_duplicate'])==int(profile[i]['duplicates'])
    save('delivery',profile)
    save('masks',reference)
    save('requests',requests)
    save('edits',actions)


if __name__=='__main__':
    if not __debug__:
        raise RuntimeError('Assertions required')
    if sys.argv[1:]==['diagnostics']:
        diagnostics()
    else:
        tag,a,b,count=sys.argv[1:]
        pairs(tag,a,b,count)
