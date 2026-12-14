"""Build the extra hold probe in the archived original only, after the primary runs."""
from prepare import root,work,sha
import json
from pathlib import Path

src=work/'original'
test=src/'Assets/Scripts/Simulation/DivProbe.cs'
s=(root/'DivProbe.cs').read_text()
s=s.replace('if((index&1)==0)','if(phase==2 || (index&1)==0)')
s=s.replace('static int phase,index,n;', '''static int phase,index,n;
        static readonly uint[,] debugBits=new uint[256,6];''')
s=s.replace('            index++;','''            if(phase==2)
            {
                var before=root.GetSubChipFromID(41528035);
                var after=root.GetSubChipFromID(755840952);
                debugBits[index,0]=before.OutputPins[2].State;
                debugBits[index,1]=before.OutputPins[3].State;
                debugBits[index,2]=after.InputPins[6].State;
                debugBits[index,3]=after.OutputPins[3].State;
                debugBits[index,4]=row.q;
                debugBits[index,5]=row.r;
            }
            index++;''')
s=s.replace('if(phase==0?index==6:', 'if(phase==0?index==6:phase==2?index==24:')
s=s.replace('            File.WriteAllText(Path.Combine(Folder,"device.txt")','''            using(var diagnostic=new StreamWriter(Path.Combine(Folder,"bus.csv")))
            {
                diagnostic.WriteLine("tick,result16,result8,b8,adder_result8,quotient,remainder");
                for(int j=0;j<24;j++)
                    diagnostic.WriteLine($"{j+1},{debugBits[j,0]},{debugBits[j,1]},{debugBits[j,2]},{debugBits[j,3]},{debugBits[j,4]},{debugBits[j,5]}");
            }
            File.WriteAllText(Path.Combine(Folder,"device.txt")''')
test.write_text(s)
build=src/'Assets/Editor/DivBuild.cs'
build.write_text(build.read_text().replace('Builds/Test.exe','Hold/Test.exe'))
print('hold probe',sha(test))

# Only the separate what-if fixture changes. No user project, timings or input files are overwritten.
folder=work/'counterfactual'
if not folder.exists():
    import shutil
    shutil.copytree(work/'inputs',folder)
f=folder/'Chips/32-bit DivF.json'
d=json.loads(f.read_bytes())
w=d['Wires']
assert w[330]['TargetPinAddress']==dict(PinOwnerID=755840952,PinID=1410227975)
assert w[330]['SourcePinAddress']==dict(PinOwnerID=41528035,PinID=766191924)
assert not any(x['ConnectedWireIndex']==330 for x in w)
del w[330]
for x in w:
    if x['ConnectedWireIndex']>330:x['ConnectedWireIndex']-=1
f.write_text(json.dumps(d,ensure_ascii=False),encoding='utf8')
print('alternative fixture',sha(f))
