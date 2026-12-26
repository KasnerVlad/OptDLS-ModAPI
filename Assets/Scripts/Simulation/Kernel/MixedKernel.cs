using System;
using System.Threading;
using Unity.Burst;
using Unity.Mathematics;

namespace DLS.Kernel
{
    // One inline word for small plans. Larger plans use three indexed bit trees.
    // Managed arrays are pinned for the duration of each synchronous call only.
    [BurstCompile]
    public sealed unsafe class MixedKernel
    {
        public enum Kind : byte { Inputs, Nand, Tri, Clock, Pulse, Key, Ram, Callback, Vacant }
        public struct Gate
        {
            public Kind Op;
            public int Input, Output, Memory, Start, End, LastRead;
            public long Due;
            public ulong Key;
            public byte Mandatory;
            internal int Extra;
        }
        public struct Slot
        {
            public uint Value;
            public int Id, Owner, Author, Parent;
            public long Stamp;
            public int Received;
        }
        public struct Edge
        {
            public int From, To, Rank;
            public bool Conflict;
        }
        // Additional single-driver routes are owned by the edited producer.
        // Zero terminates the list. Indices stay valid between pinned calls.
        internal struct AddedEdge
        {
            internal Edge Link;
            internal int Previous,Next;
        }
        internal AddedEdge[] Added=Array.Empty<AddedEdge>();
        // The opening arrays never move. Only the append area grows between
        // synchronous calls. Each appended operation owns three adjacent slots
        // (at most two inputs and one output) and space for one pulse timer.
        internal Gate[] Tail=Array.Empty<Gate>();
        internal Slot[] TailSlots=Array.Empty<Slot>();
        internal uint[] TailMemory=Array.Empty<uint>();
        int tailCount,extraRequired;
        int[] extraForced=Array.Empty<int>();

        internal int Append(bool required)
        {
            if(tailCount==Tail.Length)
            {
                int capacity=checked(Math.Max(8,tailCount*2));
                Array.Resize(ref Tail,capacity);
                Array.Resize(ref TailSlots,checked(3*capacity));
                Array.Resize(ref TailMemory,3*capacity);
                Array.Resize(ref extraForced,capacity);
            }
            int rank=checked(gates.Length+tailCount++);
            if(required) extraForced[extraRequired++]=rank;
            // No batch is executing during an edit. Queue scratch has no
            // live contents to transfer and only grows at capacity boundaries.
            if(rank>=layout.Count && rank>=64)
            {
                layout=new Tree64Layout(checked(gates.Length+Tail.Length));
                bits=new ulong[checked(3*layout.Size)];
            }
            return rank;
        }

        public struct Cursor
        {
            public int Count, Limit, Done, I, J, Period, Callback, Resume, Phase;
            public long Tick;
            public ulong Ready, Next, Always, Keys, Dirty;
            public uint Pcg, Initial;
            public long Executed, Links;
            public int Snapshot, Routes;
            internal int Front, Back, Commit, Depth, Required;
            internal int BaseCount,BaseSlots,ExtraRequired;
            internal Gate* Tail;
            internal Slot* TailSlots;
            internal uint* TailMemory;
            internal int* ExtraForced;
            internal AddedEdge* Added;
            internal ulong* Bits;
            internal int* Levels;
            internal int* Forced;
        }
        readonly Gate[] gates;
        ulong[] bits;
        readonly int[] forced;
        Tree64Layout layout;
        readonly Edge[] links;
        readonly byte[] choices;
        readonly Slot[] slots;
        readonly uint[] memory;
        public bool BurstExecuted { get; private set; }

        public MixedKernel(Gate[] gates,Edge[] links,Slot[] slots,uint[] memory)
        {
            if(gates.Length<2 || gates[0].Op!=Kind.Inputs)
                throw new ArgumentException("Mixed rank count");
            foreach(var g in gates)
            {
                int read=g.Op==Kind.Ram?5:g.Op is Kind.Nand or Kind.Tri?2:g.Op==Kind.Pulse?1:0;
                int words=g.Op==Kind.Ram?257:g.Op==Kind.Pulse?3:0;
                if(g.Op>Kind.Callback || g.Input<0 || g.Input>slots.Length-read ||
                    g.Op is not (Kind.Callback or Kind.Inputs) && (uint)g.Output>=slots.Length ||
                    g.Extra!=0 || g.Start<0 || g.End<g.Start || g.End>links.Length ||
                    g.Memory<0 || g.Memory>memory.Length-words) throw new ArgumentException("Invalid gate range");
            }
            foreach(var e in links)
                if((uint)e.From>=slots.Length || (uint)e.To>=slots.Length || (uint)e.Rank>=gates.Length)
                    throw new ArgumentException("Invalid mixed route");
            this.gates=gates; this.links=links; this.slots=slots; this.memory=memory;
            choices=new byte[links.Length];
            layout=new Tree64Layout(gates.Length);
            bits=new ulong[checked(3*layout.Size)];
            var required=new System.Collections.Generic.List<int>();
            for(int i=1;i<gates.Length;i++) if(gates[i].Mandatory!=0) required.Add(i);
            forced=required.ToArray();
        }

        public void Run(bool burst,ref Cursor state,int[] random,ref int stop)
        {
            if(random.Length!=56 || (uint)state.I>55 || (uint)state.J>55 ||
               state.Count!=gates.Length+tailCount || tailCount!=0 && state.Snapshot!=0 ||
               state.Routes!=links.Length || state.Limit<1 || state.Limit>256 ||
               (uint)state.Resume>=gates.Length || state.Count<64 &&
               ((state.Ready|state.Next|state.Always|state.Dirty)>>state.Count)!=0)
                throw new ArgumentException("Invalid continuation");
            fixed(ulong* storage=bits)
            fixed(int* offsets=layout.Offsets)
            fixed(int* always=forced)
            fixed(Cursor* c=&state)
            fixed(Gate* ops=gates)
            fixed(Gate* more=Tail)
            fixed(Slot* moreSlots=TailSlots)
            fixed(uint* moreWords=TailMemory)
            fixed(int* moreForced=extraForced)
            fixed(Slot* values=slots)
            fixed(uint* words=memory)
            fixed(Edge* edges=links)
            fixed(AddedEdge* extra=Added)
            fixed(byte* decisions=choices)
            fixed(int* rng=random)
            fixed(int* request=&stop)
            {
                c->BaseCount=gates.Length;
                c->BaseSlots=slots.Length;
                c->Tail=more;
                c->TailSlots=moreSlots;
                c->TailMemory=moreWords;
                c->ExtraForced=moreForced;
                c->ExtraRequired=extraRequired;
                if(c->Count>64)
                {
                    c->Bits=storage;
                    c->Levels=offsets;
                    c->Depth=layout.Offsets.Length;
                    c->Forced=always;
                    c->Required=forced.Length;
                    if(c->Phase==0 && c->Done==0)
                    {
                        c->Front=0;
                        c->Back=layout.Size;
                        c->Commit=layout.Size*2;
                        Array.Clear(bits,0,bits.Length);
                        for(int i=1;i<c->Count;i++)
                            if(Op(c,ops,i)->Op!=Kind.Vacant) Mark(c,c->Back,i);
                    }
                }
                c->Added=extra;
                if(burst) BurstExecuted=Dispatch(c,ops,values,words,edges,decisions,rng,request)!=0;
                else { Iterate(c,ops,values,words,edges,decisions,rng,request); BurstExecuted=false; }
                c->Tail=null;
                c->TailSlots=null;
                c->TailMemory=null;
                c->ExtraForced=null;
                c->Added=null;
                c->Bits=null;
                c->Levels=null;
                c->Forced=null;
            }
        }
        [BurstDiscard] static void Managed(ref int flag) => flag=0;
        [BurstCompile(CompileSynchronously=true)]
        static int Dispatch(Cursor* c,Gate* ops,Slot* v,uint* mem,Edge* edges,byte* choices,int* rng,int* stop)
        {
            int flag=1;
            Managed(ref flag);
            Iterate(c,ops,v,mem,edges,choices,rng,stop);
            return flag;
        }
        static void Mark(Cursor* c,int start,int index)
        {
            for(int level=0;level<c->Depth;level++)
            {
                ref ulong word=ref c->Bits[start+c->Levels[level]+(index>>6)];
                ulong old=word;
                word|=1UL<<(index&63);
                if(old!=0) break;
                index>>=6;
            }
        }
        static int Take(Cursor* c,int start)
        {
            if(c->Bits[start+c->Levels[c->Depth-1]]==0) return -1;
            int rank=0;
            for(int level=c->Depth-1;level>=0;level--)
                rank=(rank<<6)+math.tzcnt(c->Bits[start+c->Levels[level]+rank]);
            int index=rank;
            for(int level=0;level<c->Depth;level++)
            {
                ref ulong word=ref c->Bits[start+c->Levels[level]+(index>>6)];
                word&=word-1;
                if(word!=0) break;
                index>>=6;
            }
            return rank;
        }
        static int Pop(Cursor* c,bool commit)
        {
            if(c->Count>64) return Take(c,commit?c->Commit:c->Front);
            ulong w=commit?c->Dirty:c->Ready;
            if(w==0) return -1;
            if(commit) c->Dirty=w&(w-1); else c->Ready=w&(w-1);
            return math.tzcnt(w);
        }
        static void Changed(Cursor* c,int rank)
        {
            if(c->Count>64) Mark(c,c->Commit,rank);
            else c->Dirty|=1UL<<rank;
        }
        static bool Draw(Cursor* c)
        {
            uint s=c->Pcg=unchecked(c->Pcg*747796405u+2891336453u);
            uint r=unchecked(((s>>(int)((s>>28)+4))^s)*277803737u);
            return ((r>>22)^r)<uint.MaxValue/2;
        }
        static Gate* Op(Cursor* c,Gate* ops,int rank) =>
            rank<c->BaseCount ? ops+rank : c->Tail+(rank-c->BaseCount);
        static Slot* Pin(Cursor* c,Slot* slots,int index) =>
            index<c->BaseSlots ? slots+index : c->TailSlots+(index-c->BaseSlots);

        static void Transfer(Cursor* c,Slot* slots,Edge link,bool merge,bool union,int rank)
        {
            ref var dst=ref *Pin(c,slots,link.To);
            ref var src=ref *Pin(c,slots,link.From);
            uint a=dst.Value,b=src.Value;
            if(merge)
            {
                uint both=a&b,either=a|b,z=either>>16;
                b=((((union?either:both)&~z)|(either&z))&65535u)|(both&0xffff0000u);
            }
            if(!merge || b!=a) { dst.Author=src.Id; dst.Parent=src.Owner; }
            dst.Value=b;
            c->Links++;
            if(b==a || link.Rank==0) return;
            if(c->Count>64) Mark(c,link.Rank>rank?c->Front:c->Back,link.Rank);
            else if(link.Rank>rank) c->Ready|=1UL<<link.Rank;
            else c->Next|=1UL<<link.Rank;
        }
        static void Send(Cursor* c,Gate gate,int rank,Slot* v,Edge* edges)
        {
            for(int i=gate.Start;i<gate.End;i++)
            {
                var edge=edges[i];
                bool merge=false;
                if(edge.Conflict)
                {
                    ref var d=ref v[edge.To];
                    if(d.Stamp!=c->Tick) { d.Stamp=c->Tick; d.Received=0; }
                    merge=d.Received++!=0;
                }
                Transfer(c,v,edge,merge,merge && Draw(c),rank);
            }
            for(int i=gate.Extra;i!=0;i=c->Added[i].Next)
                Transfer(c,v,c->Added[i].Link,false,false,rank);
        }
        static void Snapshot(Cursor* c,Slot* v,Edge* edges,byte* choices,int first,bool commit)
        {
            for(int i=first;i<c->Routes;i++)
            {
                bool merge=i!=first && edges[i-1].To==edges[i].To;
                if(!commit && merge) choices[i]=(byte)(Draw(c)?1:0);
                Transfer(c,v,edges[i],merge,choices[i]!=0,commit?c->Count:0);
            }
        }
        static void Iterate(Cursor* c,Gate* ops,Slot* v,uint* mem,Edge* edges,byte* choices,int* rng,int* stop)
        {
            do
            {
                if(c->Phase==0)
                {
                    if(++c->I==56) c->I=1;
                    if(++c->J==56) c->J=1;
                    int x=rng[c->I]-rng[c->J];
                    if(x==int.MaxValue) x--;
                    if(x<0) x+=int.MaxValue;
                    rng[c->I]=x;
                    c->Initial=c->Pcg=(uint)x;
                    c->Tick++;
                    if(c->Count>64)
                    {
                        int top=c->Front;
                        c->Front=c->Back;
                        c->Back=top;
                        for(int i=0;i<c->Required;i++)
                            if(ops[c->Forced[i]].Op!=Kind.Vacant) Mark(c,c->Front,c->Forced[i]);
                        for(int i=0;i<c->ExtraRequired;i++)
                        {
                            int id=c->ExtraForced[i];
                            if(Op(c,ops,id)->Op!=Kind.Vacant) Mark(c,c->Front,id);
                        }
                    }
                    else { c->Ready=c->Next|c->Always; c->Next=0; }
                    // Inputs stay frozen within the batch. Single-driver slots
                    // already hold the last commit after the first tick.
                    if(c->Snapshot!=0) Snapshot(c,v,edges,choices,c->Done==0?0:ops[c->Count-1].End,false);
                    else Send(c,ops[0],0,v,edges);
                    c->Phase=1;
                }
                else if(c->Resume!=0)
                {
                    if(c->Snapshot==0) Send(c,ops[c->Resume],c->Resume,v,edges);
                    else Changed(c,c->Resume);
                    c->Resume=0;
                }
                c->Callback=0;
                int rank;
                while((rank=Pop(c,false))>=0)
                {
                    ref var g=ref *Op(c,ops,rank);
                    c->Executed++;
                    if(g.Op==Kind.Inputs) { Send(c,g,rank,v,edges); continue; }
                    if(g.Op==Kind.Callback) { c->Callback=c->Resume=rank; return; }
                    var input=Pin(c,v,g.Input);
                    var m=(rank<c->BaseCount ? mem : c->TailMemory)+g.Memory;
                    uint value=0;
                    switch(g.Op)
                    {
                        case Kind.Nand: value=1u^(input[0].Value&input[1].Value&1u); break;
                        case Kind.Tri: value=(input[1].Value&1)!=0?input[0].Value:0xffff0000u; break;
                        case Kind.Clock: value=c->Period>0 && ((c->Tick/c->Period)&1)==0?1u:0u; break;
                        case Kind.Key: value=(c->Keys&g.Key)!=0?1u:0u; break;
                        case Kind.Pulse:
                            uint high=input[0].Value&1;
                            uint left=g.Due<0?m[1]:(g.Due>c->Tick?(uint)(g.Due-c->Tick):0u);
                            if(left==0 && high!=0 && m[2]==0) left=m[0];
                            g.Due=left==0 || c->Tick>long.MaxValue-left?-1:c->Tick+left;
                            m[1]=left>0?left-1:0;
                            m[2]=high;
                            value=left>0?1u:input[0].Value>>16!=0?0xffff0000u:0u;
                            break;
                        case Kind.Ram:
                            int address=(byte)input[0].Value;
                            g.LastRead=address;
                            uint clock=input[4].Value&1;
                            if(clock!=0 && m[256]==0)
                            {
                                if((input[3].Value&1)!=0) for(int i=0;i<256;i++) m[i]=0;
                                else if((input[2].Value&1)!=0) m[address]=(ushort)input[1].Value;
                            }
                            m[256]=clock;
                            value=(ushort)m[address];
                            break;
                    }
                    var output=Pin(c,v,g.Output);
                    if(c->Snapshot!=0 && value!=output->Value) Changed(c,rank);
                    output->Value=value;
                    if(c->Snapshot==0) Send(c,g,rank,v,edges);
                }
                if(c->Snapshot!=0)
                {
                    // Commit only after all readers consumed the old values.
                    while((rank=Pop(c,true))>=0)
                    {
                        var gate=ops[rank];
                        for(int i=gate.Start;i<gate.End;i++) Transfer(c,v,edges[i],false,false,c->Count);
                    }
                    Snapshot(c,v,edges,choices,ops[c->Count-1].End,true);
                }
                c->Phase=0;
                c->Done++;
            } while(c->Done<c->Limit && Volatile.Read(ref stop[0])==0);
        }
    }
}
