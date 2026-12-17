from pathlib import Path
import csv, sys
from collections import defaultdict
from statistics import median
from analyze import base,read,save,prefix,pct
def bank():
    def load(folder):
        data=defaultdict(list)
        for r in read(folder/'activity.csv'):
            data[r['model'],r['stimulus'],int(r['activity'])].append(r)
        assert len(data)==20
        return data
    groups=defaultdict(list)
    results=[]
    for trial in range(1,22):
        paths=[base/f'{prefix}-Bank-{mode}-{trial}' for mode in ['baseline','check']]
        if any(not (p/'player.log').exists() or 'SIM_TEST_OK' not in (p/'player.log').read_text(errors='replace') for p in paths):break
        old,new=map(load,paths)
        for k,reference in old.items():
            assert len(reference)==len(new[k])==14
            for a,b in zip(reference,new[k]):
                assert all(a[f]==b[f] for f in ['rep','quiet','ticks','hash']),(trial,k,a,b)
            def measure(dataset,field):
                return median(float(r[field]) for r in dataset[k] if r['quiet']=='True')
            model,source,rate=k
            group=(trial-1)//7+1
            result=dict(model=model,stimulus=source,activity=rate,series=group,pair=trial)
            for field in ['tps','p95_us']:
                a,b=measure(old,field),measure(new,field)
                result['base_'+field]=a
                result['new_'+field]=b
                result[field+'_ratio']=b/a
            results.append(result)
            groups[k,group].append(result)
    save('bank-pairs',results)
    out=[]
    for ((model,source,rate),group),rows in groups.items():
        speed=median(r['tps_ratio'] for r in rows)
        delay=median(r['p95_us_ratio'] for r in rows)
        out.append(dict(model=model,stimulus=source,activity=rate,series=group,n=len(rows),tps_ratio=round(speed,4),
            p95_ratio=round(delay,4),passed=len(rows)==7 and speed>=.95 and delay<=1.05))
    save('bank-summary',out)
    complete=[r for r in out if r['n']==7]
    print('Bank',len(results)//20,'pairs',sum(r['passed'] for r in complete),'of',len(complete))
    print([r for r in complete if not r['passed']])
    combined=[]
    for model,source,rate in sorted({k for k,g in groups}):
        rows=[r for (k,g),group in groups.items() if k==(model,source,rate) for r in group]
        speed=median(r['tps_ratio'] for r in rows)
        delay=median(r['p95_us_ratio'] for r in rows)
        combined.append(dict(model=model,stimulus=source,activity=rate,n=len(rows),tps_ratio=round(speed,4),
                             p95_ratio=round(delay,4),meets_limits=speed>=.95 and delay<=1.05))
    save('bank-pooled',combined)
def alu():
    pairs=defaultdict(dict)
    caches=defaultdict(dict)
    switches=defaultdict(dict)
    slots=defaultdict(dict)
    gaps=[]
    transitions=defaultdict(dict)
    reruns=defaultdict(dict)
    out=[]
    for path in sorted(base.glob(prefix+'-*-*alu-*/samples.csv')):
        folder=path.parent
        if 'ALU_OK' not in (folder/'player.log').read_text(errors='replace'):continue
        _,case,mode,trial=folder.name.split('-')
        ref=base.parent/'V14-ALU'/(folder/'reference.txt').read_text().strip()
        assert (ref/'program.csv').read_bytes()==(folder/'program.csv').read_bytes()
        rows=read(path)
        expected=read(ref/'samples.csv')
        assert len(rows)==len(expected)==1296
        for a,b in zip(rows,expected):
            assert all(a[k]==b[k] for k in b if k!='stamp'),(folder,a,b)
        first,last=rows[168],rows[-8]
        hz=int((folder/'device.txt').read_text().split()[0])
        ticks=int(last['tick'])-int(first['tick'])
        assert ticks==6272*int((folder/'run.txt').read_text().split()[1])
        left,right=int(first['stamp']),int(last['stamp'])
        duration=(right-left)/hz
        frames=[int(r['stamp']) for r in read(folder/'frames.csv') if left<=int(r['stamp'])<=right]
        times=[1000*(b-a)/hz for a,b in zip(frames,frames[1:])]
        row=dict(case=case,mode=mode,trial=trial,tps=round(ticks/duration,2),
            ops=round(224/duration,3) if case!='Held' else '',fps=round(1000*len(times)/sum(times),2),
            p99_ms=round(pct(times,99),3),max_ms=round(max(times),3))
        if mode in ('alu','warmalu') and (folder/'images.txt').exists():
            images=int((folder/'images.txt').read_text())
            assert (images>0)==(mode=='warmalu'),folder
            caches[case,int(trial)][mode]=(row,images)
        if mode in ('bindalu','directalu','reversebindalu','reversedirectalu'):
            assert case=='Short' and (int((folder/'images.txt').read_text())>0)==mode.endswith('directalu'),folder
            reruns[(2 if mode.startswith('reverse') else 1,int(trial))][mode.replace('reverse','')]=row
        elif mode in ('slotalu','legacyalu'):
            args=(folder/'command.txt').read_text(encoding='utf-8-sig').split()
            count=int((folder/'slots.txt').read_text())
            assert ('-bindLutSlots' in args)==(mode=='legacyalu')==(count==0),folder
            assert int((folder/'images.txt').read_text())==2 and not (folder/'feedback.csv').exists(),folder
            for a,b in zip(frames,frames[1:]):
                if (b-a)*10<=hz:continue
                inside=[v for v in rows if a<=int(v['stamp'])<=b]
                gaps.append(dict(folder=folder.name,left=a,right=b,ms=round((b-a)*1000/hz,3),
                                 samples=len(inside),first_step=inside[0]['step'] if inside else '',
                                 last_step=inside[-1]['step'] if inside else ''))
            slots[case,int(trial)][mode]=(row,count)
        elif mode in ('onalu','offalu','oldalu'):
            if mode!='oldalu':
                args=(folder/'command.txt').read_text(encoding='utf-8-sig').split()
                assert ('-noTransitions' in args)==(mode=='offalu'),folder
                assert '-flipFeedback' not in args and '-primitiveTransitions' not in args,folder
                assert int((folder/'images.txt').read_text())==2 and not (folder/'feedback.csv').exists(),folder
            transitions[case,int(trial)][mode]=row
        elif mode not in ('alu','warmalu'):
            assert case=='Mix' and int((folder/'images.txt').read_text())>0,folder
            switches[int(trial)][mode]=row
        if mode in ('alu','oldalu'):
            pairs[case,int(trial)][mode]=row
        out.append(row)
    save('alu',out)
    print('ALU',len(out)*1296,'samples matched')
    summary=[]
    for case in ['Mix','Short','Held']:
        for group in [1,2]:
            matched=[v for (c,t),v in pairs.items() if c==case and (t-1)//7+1==group and len(v)==2]
            if not matched:continue
            ratio=median(r['alu']['tps']/r['oldalu']['tps'] for r in matched)
            row=dict(case=case,series=group,n=len(matched),v14_tps=round(median(r['oldalu']['tps'] for r in matched)),
                new_tps=round(median(r['alu']['tps'] for r in matched)),ratio=round(ratio,4))
            summary.append(row)
            print(row)
    save('alu-summary',summary)
    summary=[]
    raw=[]
    for (case,i),group in sorted(transitions.items()):
        if len(group)!=3:continue
        raw.append(dict(case=case,trial=i,series=(i-1)//7+1,order='on-off' if i%2 else 'off-on',
                        ratio_to_old=round(group['onalu']['tps']/group['oldalu']['tps'],5),
                        ratio_to_off=round(group['onalu']['tps']/group['offalu']['tps'],5)))
    save('transition-pairs',raw)
    if '--require-slots' in sys.argv:assert slots
    if slots:
        results=[]
        for (case,i),group in sorted(slots.items()):
            if len(group)!=2:continue
            a,_=group['legacyalu']
            b,count=group['slotalu']
            results.append(dict(case=case,trial=i,slots=count,legacy=a['tps'],direct=b['tps'],
                speedup=round(b['tps']/a['tps'],5),legacy_ops=a['ops'],direct_ops=b['ops']))
        save('slots',results)
        save('gaps',gaps)
        if '--require-slots' in sys.argv:
            expected={(c,i) for c in ('Mix','Short') for i in range(1,15 if '--extended' in sys.argv else 8)}
            assert {(r['case'],r['trial']) for r in results}==expected
            assert len({r['slots'] for r in results})==1
        summary=[]
        for key in ('Mix','Short'):
            for series in (1,2,0):
                rows=[r for r in results if r['case']==key and (not series or (r['trial']-1)//7+1==series)]
                if not rows:continue
                stat=dict(case=key,series=series,n=len(rows),wins=sum(r['speedup']>1 for r in rows))
                for col in ('legacy','direct','speedup','legacy_ops','direct_ops'):
                    stat[col]=round(median(r[col] for r in rows),5)
                stat['direct_fps']=round(median(slots[key,r['trial']]['slotalu'][0]['fps'] for r in rows),2)
                stat['min_ratio']=min(r['speedup'] for r in rows)
                stat['max_ratio']=max(r['speedup'] for r in rows)
                summary.append(stat)
                if series==0:print(stat)
        save('slot-summary',summary)
    for case in ['Mix','Short']:
        for series in (1,2,0):
            matched=[g for (c,i),g in transitions.items() if c==case and len(g)==3 and
                     (not series or (i-1)//7+1==series)]
            if not matched: continue
            row=dict(case=case,series=series,n=len(matched))
            for mode in ['oldalu','offalu','onalu']:
                row[mode]=round(median(g[mode]['tps'] for g in matched))
                row['ops_'+mode]=round(median(g[mode]['ops'] for g in matched),2)
                row['fps_'+mode]=round(median(g[mode]['fps'] for g in matched),2)
            for metric in ['tps','ops']:
                for mode in ['oldalu','offalu']:
                    row[metric+'_vs_'+mode]=round(median(g['onalu'][metric]/g[mode][metric] for g in matched),4)
            row['wins']=sum(g['onalu']['tps']>g['offalu']['tps'] for g in matched)
            # For even sample counts the reciprocal of the median need not
            # equal the median of the reciprocals. Measure both directions.
            row['off_vs_on']=round(median(g['offalu']['tps']/g['onalu']['tps'] for g in matched),4)
            for order in ('on-off','off-on'):
                ratios=[r['ratio_to_off'] for r in raw if r['case']==case and
                        (not series or r['series']==series) and r['order']==order]
                row['ratio_'+order]=round(median(ratios),4) if ratios else ''
            summary.append(row)
            print(row)
    save('transitions',summary)
    by_case=defaultdict(list)
    for (case,trial),modes in caches.items():
        if len(modes)==2:
            by_case[case].append(modes)
    rows=[]
    for case,matched in sorted(by_case.items()):
        def times(mode):
            return [v[mode][0]['tps'] for v in matched]
        row=dict(case=case,n=len(matched),images_min=min(v['warmalu'][1] for v in matched),
                 cold_tps=round(median(times('alu'))),warm_tps=round(median(times('warmalu'))),
                 warm_min=round(min(times('warmalu'))),warm_max=round(max(times('warmalu'))),
                 ratio=round(median(b/a for a,b in zip(times('alu'),times('warmalu'))),4))
        print(row)
        rows.append(row)
    save('alu-cache',rows)
    if reruns:
        rows=[]
        for (series,trial),group in sorted(reruns.items()):
            if len(group)!=2:continue
            a,b=group['bindalu'],group['directalu']
            rows.append(dict(series=series,trial=trial,first='bind' if (series+trial)%2==0 else 'direct',bind_tps=a['tps'],direct_tps=b['tps'],ratio=round(b['tps']/a['tps'],5),
                             bind_ops=a['ops'],direct_ops=b['ops']))
        if rows:
            save('cachepath',rows)
            print('Short, same cache',len(rows),{key:median(r[key] for r in rows) for key in ('bind_tps','direct_tps','ratio')})
    if switches:
        rows=[]
        names=['plainalu','layoutalu','groupalu','fullalu','routesalu','busesalu','cyclesalu']
        complete=[g for g in switches.values() if set(g)==set(names)]
        if not complete:return
        for name in names:
            rates=[group[name]['tps'] for group in complete]
            row=dict(variant=name,n=len(complete),median_tps=round(median(rates)),
                     ratio_to_full=round(median(g[name]['tps']/g['fullalu']['tps'] for g in complete),4),
                     ops=round(median(g[name]['ops'] for g in complete),2))
            print(row)
            rows.append(row)
        save('switches',rows)
bank()
alu()
