using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using DLS.Description;
using DLS.Game;
using DLS.Kernel;

namespace DLS.Simulation
{
    // Immutable per-definition link data. Slot numbers are local to the definition.
    internal sealed class Definition
    {
        internal readonly long Generation=EditGeneration.Next();
        internal string Hash;
        internal int Depth=1;
        internal int[] OutputDrivers;
        internal LogicBlock.Recipe Recipe;
        internal LutSlots Slots;
        internal int[] ViewOffsets;
        internal ProgramImage Image;
        internal LogicExtension Extension;
        internal bool Pure, Route, BinarySafe, Cyclic, Interactive, ViewSafe;
        internal int[] Order, Levels, Components;
        internal Dictionary<(bool,bool,bool,bool),bool> Profiles;
        internal int[][] Ports, Routes;
        internal int[] Bindings;
        internal EventPlan.LinkImage WarmLinks;
        internal TruthTable Table;
        internal int Delay;
        internal int[] OutputDelays;
        internal ArtifactCache Storage;
        internal string SourceHash;
        // Equal source hashes identify the same local placement/wire layout.
        // A parent's graph hash can still change through a child definition.
        internal List<int>[] DependencyGroups;
        internal int History;
        internal ChipDescription Source;
        internal Definition[] Children;
        // Source is an editor object. Keep the original layout even when a
        // save mutates its arrays before the old plan has been retired.
        internal int BoundaryPins;
        internal (int id,uint[] state)[] Placements;
        List<uint[]> images;
        internal uint[] Rom(uint[] data)
        {
            if(data==null || data.Length!=256) throw new InvalidDataException("Expected a 256-word ROM");
            images ??= new List<uint[]>();
            foreach(var image in images) if(image.AsSpan().SequenceEqual(data)) return image;
            var copy=(uint[])data.Clone();
            images.Add(copy);
            return copy;
        }
    }

    [Serializable]
    internal sealed class TruthTable
    {
        public int inputBits, outputBits, rowCount, delayTicks, historyTicks;
        public string encoding = "lsb0", directOp, snapshotStrategy, zPolicy, fallbackRef, replayRef;
        public byte[] values, zMasks;
        public uint[][] startupEvents;
        public int[] outputDelays;

        internal static int Width(SimPin[] pins)
        {
            int n = 0;
            foreach (var p in pins) n = checked(n+p.Width);
            return n;
        }

        internal static TruthTable Create(SimChip chip, Definition definition, Action checkpoint=null)
        {
            int n = Width(chip.InputPins), m = Width(chip.OutputPins);
            if (n>16 || m==0 || (long)m*(1<<n) > 64*1024*1024) return null;
            int bytes = (m*(1<<n)+7)/8;
            var t = new TruthTable
            {
                inputBits=n, outputBits=m, rowCount=1<<n, values=new byte[bytes], zMasks=new byte[bytes],
                zPolicy=definition.BinarySafe ? "data" : "fallback", fallbackRef=definition.Hash, replayRef=definition.Hash
            };
            var program = new PureProgram(chip);
            for (int row=0;row<t.rowCount;row++)
            {
                if((row & 63)==0) checkpoint?.Invoke();
                int index = row;
                foreach (var p in chip.InputPins)
                {
                    p.State = (uint)(index & ((1<<p.Width)-1));
                    index >>= p.Width;
                }
                program.Run();
                int bit = row*m;
                foreach (var p in chip.OutputPins)
                {
                    uint mask = (1u<<p.Width)-1;
                    // A full disconnected state is significant even outside the logical width.
                    if ((p.State & ~(mask | (mask<<16)))!=0) return null;
                    for (int b=0;b<p.Width;b++,bit++)
                    {
                        t.values[bit>>3] |= (byte)(((p.State>>b)&1)<<(bit&7));
                        t.zMasks[bit>>3] |= (byte)(((p.State>>(16+b))&1)<<(bit&7));
                    }
                }
            }
            if (!t.zMasks.Any(v=>v!=0)) t.zMasks = null;
            t.directOp = t.Recognize(chip);
            t.snapshotStrategy = t.directOp != null ? "basic" : definition.Delay>0 ? "timed" : "flat";
            t.delayTicks = t.directOp != null ? 1 : definition.Delay;
            if(t.directOp==null) t.outputDelays=definition.OutputDelays;
            t.historyTicks = t.directOp != null ? 1 : definition.History;
            return t;
        }

        string Recognize(SimChip chip)
        {
            if (zMasks != null || chip.OutputPins.Length!=1 || chip.InputPins.Length is <1 or >2 ||
                chip.InputPins.Any(p=>p.Width!=outputBits)) return null;
            int mask = (1<<outputBits)-1;
            foreach (string op in chip.InputPins.Length==1 ? new[]{"NOT"} : new[]{"AND","OR","XOR","NAND","NOR","XNOR"})
            {
                int row=0;
                for (;row<rowCount;row++)
                    if (Read(values,row*outputBits,outputBits) != (Compute(op,(uint)(row&mask),(uint)(row>>outputBits)) & mask)) break;
                if (row==rowCount) return op;
            }
            return null;
        }

        static uint Compute(string op, uint a, uint b) => op switch
        {
            "NOT"=>~a, "AND"=>a&b, "OR"=>a|b, "XOR"=>a^b, "NAND"=>~(a&b), "NOR"=>~(a|b), _=>~(a^b)
        };

        static uint Read(byte[] data,int start,int width)
        {
            int i=start>>3, shift=start&7;
            int bits=data[i];
            if (shift+width>8) bits |= data[i+1]<<8;
            return (uint)((bits>>shift)&((1<<width)-1));
        }

        internal bool Apply(SimChip c, bool direct)
        {
            int index=0, shift=0;
            foreach (var p in c.InputPins)
            {
                uint mask = (1u<<p.Width)-1;
                if (zPolicy!="data" && (p.State & ~mask)!=0) return false;
                index |= ((int)p.State & (int)mask)<<shift;
                shift += p.Width;
            }
            if (direct && directOp!=null)
            {
                c.OutputPins[0].State=Compute(directOp,c.InputPins[0].State,c.InputPins.Length==2 ? c.InputPins[1].State : 0)&((1u<<outputBits)-1);
                return true;
            }
            int bit=index*outputBits;
            foreach (var p in c.OutputPins)
            {
                p.State=Read(values,bit,p.Width) | (zMasks==null ? 0 : Read(zMasks,bit,p.Width)<<16);
                bit+=p.Width;
            }
            return true;
        }
    }

    // No readiness counters, clock, RNG, or calls into the live simulator's scheduler.
    internal sealed class PureProgram
    {
        internal static bool LowerBasic(Definition d) => d.BinarySafe && d.Table?.outputBits==1 &&
            d.Table.directOp is "AND" or "OR" or "XOR" or "NOT" or "NAND";
        internal readonly (SimChip chip, SimPin[] send)[] Code;
        public PureProgram(SimChip root,bool lowerBasic=false)
        {
            var list = new List<(SimChip,SimPin[])>();
            void Emit(SimChip c)
            {
                bool basic=lowerBasic && c!=root && LowerBasic(c.Template);
                if (c.IsBuiltin || basic) list.Add((c,c.OutputPins));
                else
                {
                    list.Add((null,c.InputPins));
                    var children = c.SubChips.OrderBy(x=>x.CreationIndex).ToArray();
                    foreach (int i in c.Template.Order) Emit(children[i]);
                    if (c!=root) list.Add((null,c.OutputPins));
                }
            }
            Emit(root);
            Code=list.ToArray();
        }

        internal void Run()
        {
            foreach (var op in Code)
            {
                if (op.chip!=null) Simulator.ProcessBuiltinChip(op.chip);
                foreach (var p in op.send)
                    foreach (var dest in p.ConnectedTargetPins) dest.Copy(p);
            }
        }
    }

    // Immutable offsets into the already verified definition image. Only
    // non-binary inputs and UI projections evaluate the internal circuit.
    // No SimChip, fanout array or reference to an instance lives in this plan.
    internal sealed class LutSlots
    {
        readonly int[] source, offsets;
        readonly int size;
        readonly Definition def;

        internal static LutSlots Create(Definition d)
        {
            if(!d.Interactive || !d.ViewSafe || d.Source.ChipType!=ChipType.Custom) return null;
            foreach(var child in d.Children)
            {
                var kind=child.Source.ChipType;
                if(kind==ChipType.Custom ? child.Slots==null :
                   !(kind is ChipType.Nand or ChipType.TriStateBuffer ||
                     kind is >= ChipType.Merge_1To4Bit and <= ChipType.Split_8To1Bit ||
                     ChipTypeHelper.IsBusOriginType(kind))) return null;
            }
            return new LutSlots(d);
        }

        LutSlots(Definition d)
        {
            def=d;
            source=new int[d.Ports.Length];
            Array.Fill(source,-1);
            foreach(var edge in d.Routes) source[edge[1]]=edge[0];
            offsets=new int[d.Children.Length];
            int at=d.Source.InputPins.Length+d.Source.OutputPins.Length;
            int inner=0;
            for(int i=0;i<offsets.Length;i++)
            {
                offsets[i]=at;
                var child=d.Children[i];
                at+=child.Source.InputPins.Length+child.Source.OutputPins.Length;
                inner=Math.Max(inner,child.Slots?.size ?? 0);
            }
            // Siblings share scratch space, never their visible outputs.
            size=checked(at+inner);
        }

        uint Read(Span<uint> values,int pin) => source[pin]<0 ? 0xffff0000u : values[source[pin]];

        void Run(Span<uint> v)
        {
            foreach(int index in def.Order)
            {
                var child=def.Children[index];
                var desc=child.Source;
                int at=offsets[index],n=desc.InputPins.Length,m=desc.OutputPins.Length;
                for(int j=0;j<n;j++) v[at+j]=Read(v,at+j);
                var input=v.Slice(at,n);
                var output=v.Slice(at+n,m);
                if(child.Slots!=null)
                {
                    var inner=v.Slice(source.Length,child.Slots.size);
                    input.CopyTo(inner);
                    child.Slots.Run(inner);
                    inner.Slice(n,m).CopyTo(output);
                }
                else Evaluate(desc.ChipType,input,output);
            }
            int first=def.Source.InputPins.Length;
            for(int i=0;i<def.Source.OutputPins.Length;i++) v[first+i]=Read(v,first+i);
        }

        static void Evaluate(ChipType kind,Span<uint> input,Span<uint> output)
        {
            switch(kind)
            {
                case ChipType.Nand: output[0]=1u^(input[0]&input[1]&1u); break;
                case ChipType.TriStateBuffer:
                    output[0]=PinState.FirstBitHigh(input[1]) ? input[0] : 0xffff0000u;
                    break;
                case ChipType.Merge_4To8Bit:
                    PinState.Set8BitFrom4BitSources(ref output[0],input[1],input[0]);
                    break;
                case ChipType.Split_8To4Bit:
                    PinState.Set4BitFrom8BitSource(ref output[0],input[0],false);
                    PinState.Set4BitFrom8BitSource(ref output[1],input[0],true);
                    break;
                case ChipType.Merge_1To4Bit:
                case ChipType.Merge_1To8Bit:
                    uint word=0;
                    foreach(uint value in input) word=(word<<1)|(value & PinState.SingleBitMask);
                    output[0]=word;
                    break;
                case ChipType.Split_4To1Bit:
                case ChipType.Split_8To1Bit:
                    for(int j=0;j<output.Length;j++)
                        output[j]=(input[0]>>(output.Length-1-j)) & PinState.SingleBitMask;
                    break;
                default:
                    if(!ChipTypeHelper.IsBusOriginType(kind)) throw new InvalidDataException("Unsupported LUT opcode");
                    output[0]=input[0];
                    break;
            }
        }

        internal void Execute(SimChip node,bool project)
        {
            var values=node.SlotValues ??= new uint[size];
            if(node.Closed)
            {
                node.Region?.FlushBit();
                node.ClosedInputs.AsSpan().CopyTo(values);
            }
            else for(int i=0;i<node.InputPins.Length;i++) values[i]=node.InputPins[i].State;
            Run(values);
            if(!project)
            {
                for(int i=0;i<node.OutputPins.Length;i++) node.OutputPins[i].State=values[node.InputPins.Length+i];
                return;
            }
            node.EnsureViewChildren();
            foreach(var child in node.SubChips)
            {
                int at=offsets[child.CreationIndex];
                foreach(var p in child.InputPins) p.State=values[at++];
                foreach(var p in child.OutputPins) p.State=values[at++];
            }
            DefinitionCompiler.PublishOrigins(node);
        }
    }

    internal sealed class DefinitionCompiler
    {
        readonly ChipLibrary library;
        readonly Dictionary<ChipDescription,Definition> known = new();
        readonly List<string> path = new();
        readonly ArtifactCache cache;
        internal bool UseImages;
        internal DefinitionCompiler(ChipLibrary library, string directory)
        {
            this.library = library;
            cache = new ArtifactCache(directory);
        }

        internal Definition CompileDependency(string name) => Compile(library.GetChipDescription(name));

        internal void Invalidate(string changed)
        {
            var visited=new HashSet<string>(ChipDescription.NameComparer);
            var pending=new Queue<string>();
            pending.Enqueue(changed);
            while(pending.Count>0)
            {
                string name=pending.Dequeue();
                if(!visited.Add(name)) continue;
                if(library.TryGetChipDescription(name,out var d)) known.Remove(d);
                foreach(var parent in library.GetDirectParentChips(name)) pending.Enqueue(parent.Name);
            }
        }

        public Definition Compile(ChipDescription d, bool persist = true, Action checkpoint=null)
        {
            checkpoint?.Invoke();
            if (known.TryGetValue(d,out var ready)) return ready;
            if (path.Contains(d.Name,ChipDescription.NameComparer))
                throw new InvalidDataException("Recursive definition: "+string.Join(" -> ",path)+" -> "+d.Name);
            path.Add(d.Name);
            try
            {
                var def = new Definition { Source=d,Interactive=UseImages };
                def.Children = d.SubChips.Select(x=>Compile(library.GetChipDescription(x.Name),true,checkpoint)).ToArray();
                checkpoint?.Invoke();
                def.Hash = UseImages ? ArtifactCache.ProgramKey(d,def.Children,out string source)
                                     : ArtifactCache.Graph(d,def.Children,out source);
                if (d.ChipType != ChipType.Custom)
                {
                    def.Extension=library.Extension(d.ChipType);
                    if(def.Extension is { } ext)
                        def.Hash=ArtifactCache.Hash(new { def.Hash, ext.ImplementationVersion,ext.ContractVersion,
                            ext.Effects,ext.Contract,SimPin.StateAbi });
                    def.Route = IsRoute(d.ChipType);
                    def.Pure = def.Route || d.ChipType is ChipType.Nand or ChipType.TriStateBuffer;
                    def.BinarySafe = d.ChipType == ChipType.Nand;
                    def.Delay = def.History = def.Route ? 0 : 1;
                }
                else
                {
                    def.SourceHash=source;
                    def.Depth=1+def.Children.Select(c=>c.Depth).DefaultIfEmpty().Max();
                    bool saved = persist && library.TryGetChipDescription(d.Name ?? "",out var original) && original==d;
                    var image=UseImages && saved && library.CacheDirectory!=null ? new ProgramImage(library.CacheDirectory,def) : null;
                    def.Image=image;
                    Analyze(def,checkpoint);
                    checkpoint?.Invoke();
                    bool loaded=image?.TryLoad(checkpoint)==true;
                    if(loaded && def.Table?.directOp!=null) def.Delay=def.History=1;
                    if (!loaded && def.Pure && !def.Route && d.InputPins.Sum(p=>(int)p.BitCount)<=16 && d.OutputPins.Length>0)
                    {
                        def.Table = saved ? cache.ReadTable(def,source) : null;
                        if (def.Table == null)
                        {
                            var scratch = Instantiate(def,-1,null,checkpoint:checkpoint);
                            def.Table = TruthTable.Create(scratch,def,checkpoint);
                            checkpoint?.Invoke();
                            if (def.Table != null && def.Table.snapshotStrategy=="timed" && def.Delay>1)
                                def.Table.startupEvents = SnapshotReference.Startup(Instantiate(def,-1,null,checkpoint:checkpoint),def.Delay);
                            checkpoint?.Invoke();
                            if (saved && def.Table!=null) cache.WriteTable(def,source);
                        }
                        if (def.Table?.directOp!=null) def.Delay=def.History=1;
                    }
                    if (saved)
                    {
                        checkpoint?.Invoke();
                        def.Storage=cache;
                        if(!loaded)
                        {
                            if(image==null) cache.Link(def,source);
                            image?.Save();
                        }
                    }
                }
                def.ViewSafe=def.Pure && def.Extension==null && !d.HasDisplay() &&
                    def.Children.All(c=>c.ViewSafe);
                def.Slots=LutSlots.Create(def);
                if((def.BinarySafe || def.Slots!=null) && def.Table!=null ||
                   def.Interactive && def.Pure && def.Table==null && d.ChipType==ChipType.Custom && def.Children.Length>=8)
                {
                    def.OutputDrivers=Enumerable.Repeat(-1,d.OutputPins.Length).ToArray();
                    foreach(var edge in def.Routes)
                    {
                        int index=edge[1]-d.InputPins.Length;
                        if((uint)index<def.OutputDrivers.Length) def.OutputDrivers[index]=edge[0];
                    }
                }
                if (persist) known[d]=def;
                return def;
            }
            finally { path.RemoveAt(path.Count-1); }
        }

        internal static bool IsRoute(ChipType type) =>
            type is >= ChipType.Merge_1To4Bit and <= ChipType.Split_8To1Bit || ChipTypeHelper.IsBusOriginType(type) || ChipTypeHelper.IsBusTerminusType(type);

        static void Analyze(Definition def, Action checkpoint)
        {
            var d=def.Source;
            int n=def.Children.Length;
            def.BoundaryPins=d.InputPins.Length+d.OutputPins.Length;
            def.Placements=d.SubChips.Select(s=>(s.ID,(uint[])s.InternalData?.Clone())).ToArray();
            var groups=new Dictionary<Definition,List<int>>();
            var nodes=new Dictionary<int,int>();
            var ports=new Dictionary<(int,int), (int width,bool source,int slot)>();
            var layout=new List<int[]>();
            void Add(int id,int owner,PinDescription p,bool source)
            {
                if (p.BitCount is not (PinBitCount.Bit1 or PinBitCount.Bit4 or PinBitCount.Bit8) ||
                    !ports.TryAdd((id,owner<0 ? 0 : p.ID),((int)p.BitCount,source,layout.Count)))
                    throw new InvalidDataException($"{d.Name}: invalid pin {id}/{p.ID}");
                layout.Add(new[]{id,p.ID,(int)p.BitCount,source?1:0});
            }
            foreach (var p in d.InputPins) { nodes.Add(p.ID,-1); Add(p.ID,-1,p,true); }
            foreach (var p in d.OutputPins) { nodes.Add(p.ID,-1); Add(p.ID,-1,p,false); }
            for (int i=0;i<n;i++)
            {
                int id=d.SubChips[i].ID;
                nodes.Add(id,i);
                var type=def.Children[i];
                if(!groups.TryGetValue(type,out var group)) groups.Add(type,group=new List<int>());
                group.Add(i);
                var child=type.Source;
                foreach (var p in child.InputPins) Add(id,i,p,false);
                foreach (var p in child.OutputPins) Add(id,i,p,true);
            }
            def.DependencyGroups=groups.Values.ToArray();
            def.Ports=layout.ToArray();
            def.Routes=new int[d.Wires.Length][];
            int route=0;
            var indegree=new int[n];
            var edges=new List<int>[n];
            for(int i=0;i<n;i++) edges[i]=new List<int>();
            var driven=new HashSet<(int,int)>();
            bool pure=def.Children.All(c=>c.Pure), uniform=true;
            int[] depth=Enumerable.Repeat(-1,n+1).ToArray();
            var outputDepth=new int[d.OutputPins.Length];
            var outputIndex=new Dictionary<int,int>();
            for(int i=0;i<outputDepth.Length;i++) outputIndex.Add(d.OutputPins[i].ID,i);
            var exits=new List<(int source,int pin)>();
            foreach (var w in d.Wires)
            {
                if((route & 255)==0) checkpoint?.Invoke();
                var a=w.SourcePinAddress; var b=w.TargetPinAddress;
                var key=(b.PinOwnerID,b.PinID);
                if (!ports.TryGetValue((a.PinOwnerID,a.PinID),out var src) || !ports.TryGetValue(key,out var dst)
                    || !src.source || dst.source || src.width!=dst.width)
                    throw new InvalidDataException($"{d.Name}: invalid wire {a} -> {b}");
                def.Routes[route++]=new[]{src.slot,dst.slot};
                if (!driven.Add(key)) pure=false;
                int from=nodes[a.PinOwnerID], to=nodes[b.PinOwnerID];
                if (to<0)
                {
                    exits.Add((from,outputIndex[b.PinOwnerID]));
                    to=n;
                }
                if (from>=0)
                {
                    edges[from].Add(to);
                    if(to<n) indegree[to]++;
                }
                else depth[to]=0;
            }
            def.Bindings=BuildBindings(def);
            var order=new List<int>();
            var queue=new Queue<int>();
            def.Levels=new int[n];
            for(int i=0;i<n;i++) if(indegree[i]==0) queue.Enqueue(i);
            while(queue.Count>0)
            {
                int i=queue.Dequeue();
                order.Add(i);
                var child=def.Children[i];
                int start=Math.Max(0,depth[i]);
                int end=start+child.Delay;
                if (!child.Route && (child.Delay<=0 || child.OutputDelays!=null)) uniform=false;
                def.Levels[i]=end;
                def.History=Math.Max(def.History,start+child.History);
                foreach(int j in edges[i])
                {
                    if (j<n && depth[j]>=0 && depth[j]!=end) uniform=false;
                    depth[j]=Math.Max(depth[j],end);
                    if (j<n && --indegree[j]==0) queue.Enqueue(j);
                }
            }
            def.Cyclic=order.Count!=n;
            def.Components=def.Cyclic ? def.Image?.BindComponents(edges,null,checkpoint)??Components(edges)
                                      : Enumerable.Range(0,n).ToArray();
            def.Pure=pure && !def.Cyclic;
            def.Route=def.Pure && def.Children.All(c=>c.Route);
            def.BinarySafe=def.Pure && def.Children.All(c=>c.BinarySafe) && !d.Wires.Any(w=>nodes[w.SourcePinAddress.PinOwnerID]<0 && nodes[w.TargetPinAddress.PinOwnerID]<0);
            // Different outputs can have separate deadlines. A reconvergence
            // within a single output, or a zero-delay tap, stays in the flat plan.
            foreach(var (source,pin) in exits) outputDepth[pin]=source<0 ? 0 : def.Levels[source];
            if(uniform && def.Pure && outputDepth.Length>0 && outputDepth.All(t=>t>0))
            {
                def.Delay=outputDepth.Max();
                if(outputDepth.Any(t=>t!=def.Delay)) def.OutputDelays=outputDepth;
            }
            def.Order=order.ToArray();
        }

        // Kosaraju on local instance indices. Ignore the external output sentinel.
        internal static int[] Components(List<int>[] edges,int[] topo=null)
        {
            int n=edges.Length;
            var incoming=Enumerable.Range(0,n).Select(_=>new List<int>()).ToArray();
            for(int i=0;i<n;i++) foreach(int j in edges[i]) if(j<n) incoming[j].Add(i);
            var seen=new bool[n];
            var order=new Stack<int>();
            var work=new Stack<int>();
            for(int i=0;i<n;i++)
            {
                work.Push(i);
                while(work.Count>0)
                {
                    int j=work.Pop();
                    if(j<0) { order.Push(~j); continue; }
                    if(seen[j]) continue;
                    seen[j]=true;
                    work.Push(~j);
                    foreach(int k in edges[j]) if(k<n) work.Push(k);
                }
            }
            var component=Enumerable.Repeat(-1,n).ToArray();
            int index=0;
            while(order.Count>0)
            {
                int root=order.Pop();
                if(component[root]>=0) continue;
                if(topo!=null) topo[root]=index++;
                work.Push(root);
                while(work.Count>0)
                {
                    int j=work.Pop();
                    if(component[j]>=0) continue;
                    component[j]=root;
                    foreach(int k in incoming[j]) work.Push(k);
                }
            }
            return component;
        }

        // Only the deletion/relink path supplies an old tree. Consume unchanged
        // instances in place at a stopped batch boundary, retaining their queues,
        // memory, internal connections and ordering without spending RNG draws.
        public static SimChip Instantiate(Definition def,int id,uint[] state,SimChip previous=null,SimulationRandom random=null,bool lazy=false,Action checkpoint=null,bool directChildren=false)
        {
            var d=def.Source;
            // A mixed parent still owns the external wires. Use the portable
            // recipe only for islands that Emit would lower to one native op.
            if(directChildren && id!=-1 && def.Table==null && def.Children.Length>=8 &&
               def.OutputDrivers!=null && CanExecuteImage(def))
                return new SimChip(d,id,state,Array.Empty<SimChip>(),random) { Template=def,ImageView=true };
            if(lazy && directChildren && DirectImages && SlotTables && id!=-1 && def.Slots!=null &&
               def.Table!=null && def.OutputDrivers.All(i=>i>=0))
                return new SimChip(d,id,state,Array.Empty<SimChip>(),random) { Template=def,Closed=true,SlotView=true };
            // Closed LUT instances cannot contain state, conflicts or foreign effects.
            if(lazy && id!=-1 && def.OutputDrivers!=null && def.Table?.zPolicy=="data" &&
                d.Displays is not { Length: >0 } && def.OutputDrivers.All(i=>i>=0))
                return new SimChip(d,id,state,Array.Empty<SimChip>(),random) { Template=def,Closed=true };
            var children=def.Children.Length==0 ? Array.Empty<SimChip>() : new SimChip[def.Children.Length];
            for(int i=0;i<children.Length;i++)
            {
                if((i & 255)==0) checkpoint?.Invoke();
                var sub=d.SubChips[i];
                var old=previous?.TryGetSubChipFromID(sub.ID).chip;
                if(old?.Template!=null && old.Template.Hash==def.Children[i].Hash)
                {
                    old.numConnectedInputs=old.numInputsReady=0;
                    foreach(var pin in old.InputPins) { pin.numInputConnections=0; pin.Sources=null; }
                    foreach(var pin in old.OutputPins) { pin.ConnectedTargetPins=Array.Empty<SimPin>(); pin.EdgeGenerations=null; }
                    children[i]=old;
                }
                else
                {
                    if(old?.Template!=null && !ChipDescription.NameMatch(old.Template.Source.Name,sub.Name)) old=null;
                    children[i]=Instantiate(def.Children[i],sub.ID,sub.InternalData,old,random,lazy && !def.Pure,checkpoint,directChildren && !def.Pure);
                }
            }
            bool rom=d.ChipType==ChipType.Rom_256x16;
            var c=new SimChip(d,id,rom ? null : state,children,random) { Template=def };
            if(rom) c.ShareRom(def.Rom(state));
            Connect(def,c,children);
            if(previous!=null)
                foreach(var child in children)
                    foreach(var pin in child.InputPins)
                        if(pin.numInputConnections==0) pin.Reset(false);
            return c;
        }

        internal static void Expand(SimChip c)
        {
            if(!c.Closed) return;
            c.Region?.FlushBit(expanding:true);
            var def=c.Template;
            if(c.SlotView) Materialize(c);
            else
            {
                var children=new SimChip[def.Children.Length];
                for(int i=0;i<children.Length;i++)
                {
                    var sub=def.Source.SubChips[i];
                    children[i]=Instantiate(def.Children[i],sub.ID,sub.InternalData);
                    children[i].Parent=c;
                    children[i].CreationIndex=i;
                }
                c.SubChips=children;
                Connect(def,c,children);
            }
            c.Closed=false;
            if(c.ClosedInputs!=null)
            {
                for(int i=0;i<c.InputPins.Length;i++)
                    (c.InputPins[i].State,c.ClosedInputs[i])=(c.ClosedInputs[i],c.InputPins[i].State);
                var outputs=c.OutputPins.Select(p=>p.State).ToArray();
                Simulator.OrderExpanded(c);
                for(int i=0;i<c.OutputPins.Length;i++) c.OutputPins[i].State=outputs[i];
                for(int i=0;i<c.InputPins.Length;i++) c.InputPins[i].State=c.ClosedInputs[i];
                c.ClosedInputs=null;
            }
        }

        // Resolve the definition-local slot numbers once. Negative offsets
        // select output pins. Each source owns a consecutive range of targets.
        static int[] BuildBindings(Definition def)
        {
            if(def.Routes.Length==0) return Array.Empty<int>();
            var ports=new (int owner,int offset)[def.Ports.Length];
            int cursor=0;
            for(int owner=-1;owner<def.Children.Length;owner++)
            {
                var source=owner<0?def.Source:def.Children[owner].Source;
                for(int i=0;i<source.InputPins.Length;i++) ports[cursor++]=(owner,i);
                for(int i=0;i<source.OutputPins.Length;i++) ports[cursor++]=(owner,~i);
            }
            int[] counts=new int[ports.Length];
            int length=0;
            foreach(var pair in def.Routes)
                length=checked(length+(counts[pair[0]]++==0 ? 5 : 2));
            var links=new int[length];
            int pos=0;
            for(int i=0;i<counts.Length;i++)
            {
                int n=counts[i];
                if(n==0) continue;
                links[pos++]=ports[i].owner;
                links[pos++]=ports[i].offset;
                links[pos++]=n;
                counts[i]=pos;
                pos+=2*n;
            }
            foreach(var pair in def.Routes)
            {
                ref int index=ref counts[pair[0]];
                var target=ports[pair[1]];
                links[index++]=target.owner;
                links[index++]=target.offset;
            }
            return links;
        }

        static SimPin ResolvePin(SimChip root,SimChip[] children,int owner,int offset)
        {
            var node=owner<0 ? root : children[owner];
            return offset<0 ? node.OutputPins[~offset] : node.InputPins[offset];
        }

        internal static bool SlotTables=Array.IndexOf(Environment.GetCommandLineArgs(),"-bindLutSlots")<0;
        internal static bool DirectImages=Array.IndexOf(Environment.GetCommandLineArgs(),"-bindImages")<0;
#if SIM_TEST || UNITY_EDITOR
        internal static long InstanceBindings, RouteBindings;
#endif
        internal static bool CanExecuteImage(Definition d) =>
            DirectImages && d?.Interactive==true && d.ViewSafe && !d.Route &&
            d.Source.InputPins.Length>0 && (d.Table==null || !Simulator.UseTables) &&
            Simulator.Native && !Simulator.DenseReference && Simulator.Model==PropagationModel.SimpleDLS &&
            d.Recipe is { } recipe && recipe.Options==
                (Simulator.Pack,Simulator.Burst,LogicBlock.Simplify,LogicBlock.Fold,LogicBlock.Cse);

        internal static SimChip OpenRoot(Definition d,SimulationRandom random,Action checkpoint)
        {
            if(CanExecuteImage(d))
                return new SimChip(d.Source,-1,null,Array.Empty<SimChip>(),random) { Template=d,ImageView=true };
            return Instantiate(d,-1,null,null,random,
                Simulator.Model==PropagationModel.SimpleDLS && Simulator.UseTables,checkpoint,directChildren:true);
        }

        // UI source colours use the immediate wire owner. Read it from the
        // definition for this level only, without constructing fanout arrays.
        internal static void PublishOrigins(SimChip node)
        {
            var links=node.Template.Bindings;
            for(int pos=0;pos<links.Length;)
            {
                var source=ResolvePin(node,node.SubChips,links[pos],links[pos+1]);
                int count=links[pos+2];
                pos+=3;
                for(int i=0;i<count;i++,pos+=2)
                {
                    var target=ResolvePin(node,node.SubChips,links[pos],links[pos+1]);
                    target.latestSourceID=source.ID;
                    target.latestSourceParentChipID=source.parentChip.ID;
                }
            }
        }

        internal static void MaterializeImages(SimChip node)
        {
            if(node.SlotView && node.Closed) Expand(node);
            else if(node.ImageView) Materialize(node);
            else foreach(var child in node.SubChips) MaterializeImages(child);
        }

        internal static void Materialize(SimChip node)
        {
            if(!node.ImageView && !node.SlotView) return;
            node.EnsureViewChildren();
            foreach(var child in node.SubChips) Materialize(child);
            Connect(node.Template,node,node.SubChips);
            node.ImageView=node.SlotView=false;
            node.SlotValues=null;
        }

        static void Connect(Definition def,SimChip c,SimChip[] children)
        {
#if SIM_TEST || UNITY_EDITOR
            InstanceBindings++;
            RouteBindings+=def.Routes?.Length??0;
#endif
            var links=def.Bindings;
            if(links==null) return;
            for(int pos=0;pos<links.Length;)
            {
                var from=ResolvePin(c,children,links[pos],links[pos+1]);
                int count=links[pos+2];
                pos+=3;
                from.EdgeGenerations=null;
                var targets=from.ConnectedTargetPins=new SimPin[count];
                for(int i=0;i<count;i++)
                {
                    var to=targets[i]=ResolvePin(c,children,links[pos],links[pos+1]);
                    pos+=2;
                    to.AddSource(from);
                    if(++to.numInputConnections==1 && to.isInput) to.parentChip.numConnectedInputs++;
                }
            }
        }
    }
}
