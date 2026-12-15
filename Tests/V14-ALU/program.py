"""Create an external microcode stream. No computed result is supplied to a circuit input."""
import csv,sys,shutil
from pathlib import Path
here=Path(__file__).resolve().parent
dest=here/sys.argv[1]
mode=sys.argv[2]
half=int(sys.argv[3])
n=int(sys.argv[4])
debug=mode=='debug'
dest.mkdir()
shutil.copytree(here/'scratch/source',dest/'scratch/Projects/32-bit Computer')
prog=(dest/'program.csv').open('w',newline='')
stream=csv.writer(prog)
stream.writerow('ticks clock controls address value opcode mark name'.split())
code=12
addr=val=0
def phase(clock,control,name,mark=0,ticks=None):
    stream.writerow([ticks or half,clock,sum(1<<(x-18) for x in control),addr,val,code,mark or int(debug),name])
def cycle(name,*control,mark=0):
    phase(1,control,name)
    phase(0,control,name,mark)
def write(r,x):
    global addr,val
    addr,val=r,x
    cycle('immediate',48,49)
    cycle('address_data',20,21,29,30)
    cycle('write',33,mark=1)
def fetch(r,latch,label):
    global addr
    addr=r
    cycle('select'+label,48)
    cycle('address'+label,20,29)
    cycle('read'+label,32,31)
    cycle('load'+label,35,latch,mark=2)
def operation(a,b,c,opcode):
    global addr,code
    code=opcode
    fetch(a,36,'A')
    fetch(b,37,'B')
    cycle('count',38,44)
    cycle('compute',38,mark=3)
    addr=c
    cycle('return',48)
    cycle('dest',20,29)
    cycle('result',42,30,28,39,40,mark=4)
    cycle('commit',33,mark=5)
def checkreg(r):
    global addr
    addr=r
    cycle('verify_address',48)
    cycle('verify_select',20,29)
    cycle('verify_read',32,31)
    cycle('verify_output',35,mark=6)
def init():
    global val
    phase(0,[],'reset',1,500)
    val=1
    cycle('pc_value',49)
    cycle('pc_latch',21,47)
    write(1,0)
    write(2,1)
    write(3,7)
    write(4,0x12345678)
def fib(i):
    operation(1+i%3,1+(i+1)%3,1+(i+2)%3,13)
init()
if mode=='sweep':
    write(3,0x71934a78)
    write(4,0x13841db3)
    for op in (12,13,14,11,6,8,9,10,7,5,4,2,15):
        operation(3,4,5,op)
        checkreg(5)
if debug:
    for i in (1,2,3,4):checkreg(i)
    operation(3,4,5,12)
    checkreg(5)
    operation(5,3,6,6)
    checkreg(6)
    for i in range(n):operation(1+i%3,1+(i+1)%3,1+(i+2)%3,12)
    for i in (1,2,3):checkreg(i)
if mode=='probe':
    for r in (7,12,15):
        write(r,0x12345678)
        checkreg(r)
        addr,val=r,0xabcdef59
        cycle('immediate',48,49)
        cycle('address_data',20,21,29,30)
        phase(1,[33],'pulse_begin')
        phase(1,[],'pulse_end')
        phase(0,[],'clock_end')
        checkreg(r)
if mode=='registers':
    for r in range(1,16):write(r,0x98763410+r)
    for r in range(1,16):checkreg(r)
if mode in ('fib','mix','clock','idle'):
    write(4,0x811c9dc5)
    write(5,0x01000193)
    write(6,0)
    acc=7 if sys.argv[1] in ['Pilot','Nominal','Fast'] else 8
    write(acc,0)
    for i in range(n):
        if mode in ('clock','idle'):
            for j in range(56):
                phase(int(mode=='clock'),[],'control')
                phase(0,[],'control',int(j%14 in (3,7,9,12,13)))
            continue
        fib(i)
        if mode=='mix':
            r=1+(i+2)%3
            operation(acc,r,acc,13)
            operation(4,r,6,6)
            operation(6,5,4,15)
    for r in (1,2,3,4,5,6,acc):checkreg(r)
prog.close()
(dest/'run.txt').write_text(f'{mode} {half} {n}\n')
