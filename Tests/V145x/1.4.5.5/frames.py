"""Check independent Unity frame, rendering, publication and batch counters."""
from buses import alu,measure
import sys


def classify(frames,hz):
    missing=unrendered=unpublished=idle=late=lag=0
    for a,b in zip(frames,frames[1:]):
        assert all(b[key]>=a[key] for key in a)
        assert b['completed']>=b['published'] and b['frame']>a['frame']
        missing+=b['frame']-a['frame']-1
        unrendered+=b['rendered']==a['rendered']
        unpublished+=b['publications']==a['publications']
        idle+=b['completed']==a['completed']
        lag+=b['completed']>a['completed'] and b['published']==a['published']
        late+=120*(b['stamp']-a['stamp'])>hz
    return dict(intervals=len(frames)-1,missing=missing,no_render=unrendered,
                no_publish=unpublished,no_batch=idle,lag=lag,over_budget=late)


def check(tag):
    path=alu.directory(tag)
    hz=int((path/'device.txt').read_text().split()[0])
    rows=measure.rows(path/'samples.csv')
    if '-Held' in tag:
        lo,hi=rows[168],rows[-8]
    else:
        program=measure.rows(path/'program.csv')
        commits=[row for row in rows if program[int(row['step'])]['mark']=='5'][31:]
        lo,hi=commits[0],commits[-1]
    frames=[{k:int(v) for k,v in r.items()} for r in measure.rows(path/'frames.csv')
            if int(lo['stamp'])<=int(r['stamp'])<=int(hi['stamp'])]
    counts=classify(frames,hz)
    assert len(frames)>3 and counts['missing']==0
    damaged=classify(frames[:2]+frames[3:],hz)
    assert damaged['missing']==1
    return dict(tag=tag,**counts)


if __name__=='__main__':
    if not __debug__:
        raise SystemExit('Assertions required')
    sample=[dict(stamp=i,frame=i,rendered=i//2,completed=i//3,published=i//4,
                 publications=i//4) for i in range(5)]
    assert classify(sample,120)==dict(intervals=4,missing=0,no_render=2,no_publish=3,
                                      no_batch=3,lag=1,over_budget=0)
    for file in sys.argv[1:]:
        with (measure.HERE/(file+'.tsv')).open(encoding='utf8') as stream:
            next(stream)
            measure.save(file+'-frames',[check(row.split('\t')[0]) for row in stream])
