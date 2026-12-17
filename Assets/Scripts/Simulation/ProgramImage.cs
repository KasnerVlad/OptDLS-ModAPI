using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using DLS.Kernel;

namespace DLS.Simulation
{
    // Portable linked definition image. Only data and local indices are
    // persisted. No instance state or pointers are part of the image.
    internal sealed partial class ProgramImage
    {
        const int Format=5, Limit=32*1024*1024;
        readonly string path;
        readonly Definition def;
        internal string LayoutPath => Path.ChangeExtension(path,"layout");
        internal static int Hits, RejectedRecipes;
#if SIM_TEST
        internal static long ReadBytes;
#endif
        // The compiler records a separate receipt when it emits native code.
        // A valid opcode substitution can pass all bounds checks and even an
        // updated in-file checksum. This detects an independently altered file,
        // not a trusted signature against replacement of the whole directory.
        string Receipt => Path.ChangeExtension(path,"recipe.sha256");
        bool MatchesReceipt(byte[] hash)
        {
            using var stream=File.OpenRead(Receipt);
            if(stream.Length!=hash.Length) return false;
            using var reader=new BinaryReader(stream);
            var receipt=reader.ReadBytes(hash.Length);
#if SIM_TEST
            ReadBytes+=receipt.Length;
#endif
            return receipt.SequenceEqual(hash);
        }
        internal ProgramImage(string directory,Definition def)
        {
            this.def=def;
            path=Path.Combine(directory,"Compiled","Programs",def.Hash+".bin");
        }

        static bool Recoverable(Exception e) => e is IOException or UnauthorizedAccessException or
            ArgumentException or OverflowException or NotSupportedException or FormatException;

        internal bool TryLoad(Action checkpoint=null)
        {
            if(!File.Exists(path)) return false;
            try
            {
                using var file=File.OpenRead(path);
                if(file.Length<64 || file.Length>Limit) return false;
                using var reader=new BinaryReader(file);
                byte[] hash=reader.ReadBytes(32), body=reader.ReadBytes((int)file.Length-32);
#if SIM_TEST
                ReadBytes+=hash.Length+body.Length;
#endif
                using var sha=SHA256.Create();
                if(!hash.SequenceEqual(sha.ComputeHash(body))) return false;
                using var data=new BinaryReader(new MemoryStream(body,false));
                checkpoint?.Invoke();
                if(data.ReadInt32()!=0x534c444f || data.ReadInt32()!=Format ||
                   data.ReadInt32()!=ArtifactCache.Rules || data.ReadString()!=def.Hash) return false;
                // The source compiler has validated all port addresses, widths,
                // order and cyclic regions. Reject even rehashed invalid routes.
                int[] Verify(int[] expected)
                {
                    if(data.ReadInt32()!=expected.Length) throw new InvalidDataException();
                    var a=new int[expected.Length];
                    for(int i=0;i<a.Length;i++)
                        if((a[i]=data.ReadInt32())!=expected[i]) throw new InvalidDataException();
                    return a;
                }
                var order=Verify(def.Order);
                Verify(def.Components);
                Verify(def.Levels);
                for(int i=0;i<def.Ports.Length;i++)
                {
                    if((i&1023)==0) checkpoint?.Invoke();
                    Verify(def.Ports[i]);
                }
                var routes=new int[def.Routes.Length][];
                for(int i=0;i<routes.Length;i++) routes[i]=Verify(def.Routes[i]);
                var bindings=Verify(def.Bindings);
                TruthTable t=null;
                if(data.ReadBoolean())
                {
                    int n=def.Source.InputPins.Sum(p=>(int)p.BitCount);
                    int m=def.Source.OutputPins.Sum(p=>(int)p.BitCount);
                    if(!def.Pure || def.Route || n>16 || m==0 || ((long)m<<n)>64*1024*1024) return false;
                    int size=((m<<n)+7)/8;
                    byte[] Bytes()
                    {
                        if(data.ReadInt32()!=size) throw new InvalidDataException();
                        var a=data.ReadBytes(size);
                        if(a.Length!=size) throw new EndOfStreamException();
                        return a;
                    }
                    t=new TruthTable { inputBits=n,outputBits=m,rowCount=1<<n,values=Bytes(),
                        zMasks=data.ReadBoolean()?Bytes():null, fallbackRef=def.Hash,replayRef=def.Hash,
                        zPolicy=def.BinarySafe?"data":"fallback" };
                    string op=data.ReadString();
                    if(op.Length>0)
                    {
                        if(op is not ("AND" or "OR" or "XOR" or "NAND" or "NOT" or "NOR" or "XNOR") ||
                           def.Source.OutputPins.Length!=1 || def.Source.InputPins.Length!=(op=="NOT"?1:2) ||
                           def.Source.InputPins.Any(p=>(int)p.BitCount!=m)) return false;
                        t.directOp=op;
                    }
                    t.delayTicks=t.directOp!=null ? 1 : def.Delay;
                    t.historyTicks=t.directOp!=null ? 1 : def.History;
                    t.snapshotStrategy=t.directOp!=null ? "basic" : def.Delay>0 ? "timed" : "flat";
                    if(t.directOp==null) t.outputDelays=def.OutputDelays;
                    if(t.delayTicks>1)
                    {
                        int pins=def.Source.OutputPins.Length;
                        if((long)(t.delayTicks-1)*pins*4>data.BaseStream.Length-data.BaseStream.Position) return false;
                        t.startupEvents=new uint[t.delayTicks-1][];
                        for(int i=0;i<t.startupEvents.Length;i++)
                        {
                            var row=t.startupEvents[i]=new uint[pins];
                            for(int j=0;j<pins;j++) row[j]=data.ReadUInt32();
                        }
                    }
                }
                bool executable=data.ReadBoolean();
                if(executable && (!File.Exists(Receipt) || !MatchesReceipt(hash)))
                {
                    RejectedRecipes++;
                    Simulator.CacheWarning="Missing or mismatched executable cache receipt: "+def.Hash;
                    return false;
                }
                var recipe=executable?ReadRecipe(data,checkpoint):null;
                if(data.BaseStream.Position!=data.BaseStream.Length) return false;
                def.Recipe=recipe;
                def.Table=t;
                def.Order=order;
                def.Routes=routes;
                def.Bindings=bindings;
                Hits++;
                return true;
            }
            catch(Exception e) when(Recoverable(e) || e is InvalidDataException) { return false; }
        }

        LogicBlock.Recipe ReadRecipe(BinaryReader reader,Action checkpoint)
        {
            int size=reader.ReadInt32(), groups=reader.ReadInt32(), count=reader.ReadInt32();
            int rankCount=reader.ReadInt32();
            if(rankCount<0 || rankCount>1000000 || rankCount!=0 && rankCount!=count-groups)
                throw new InvalidDataException("Original rank count");
            int[] ranks=null;
            if(rankCount>0)
            {
                ranks=new int[rankCount];
                var seen=new bool[rankCount];
                for(int i=0;i<rankCount;i++)
                {
                    int rank=ranks[i]=reader.ReadInt32();
                    if((uint)rank>=rankCount || seen[rank]) throw new InvalidDataException("Original rank");
                    seen[rank]=true;
                }
            }
            int viewCount=reader.ReadInt32();
            int first=checked(3+def.Source.InputPins.Length);
            if(!def.Pure || def.Route || groups<0 || count<0 || count>1000000 || groups>count/3 ||
               size!=checked(first+count-groups) ||
               viewCount<0 || 21L*count+4L*(viewCount+(long)def.Source.OutputPins.Length)!=reader.BaseStream.Length-reader.BaseStream.Position ||
               viewCount!=LogicBlock.ViewSize(def))
                throw new InvalidDataException("Invalid instruction section");
            var viewSlots=new int[viewCount];
            for(int i=0;i<viewSlots.Length;i++)
            {
                if((i&4095)==0) checkpoint?.Invoke();
                if((uint)(viewSlots[i]=reader.ReadInt32())>=size) throw new InvalidDataException("View slot");
            }
            var code=new Instruction[count];
            int slot=first,word=0,remaining=0,groupStart=0;
            for(int i=0;i<count;i++)
            {
                if((i&1023)==0) checkpoint?.Invoke();
                var op=new Instruction { Kind=(Logic)reader.ReadByte(), A=reader.ReadInt32(), B=reader.ReadInt32(),
                    Dest=reader.ReadInt32(), Shift=reader.ReadInt32(), Mask=reader.ReadUInt32() };
                if(op.Kind==Logic.Packed)
                {
                    if(remaining!=0 || op.A!=word++ || op.B<2 || op.B>64 || op.B>=count-i ||
                       op.Shift>op.A || op.Shift < -slot || (int)op.Mask>op.A || (int)op.Mask < -slot)
                        throw new InvalidDataException("Invalid packed header");
                    remaining=op.B;
                    groupStart=slot;
                }
                else
                {
                    int available=remaining>0?groupStart:slot;
                    if(op.Kind>Logic.OrShift || (uint)op.A>=available || (uint)op.B>=available ||
                       op.Dest!=slot++ || (uint)op.Shift>31 ||
                       remaining>0 && (op.Kind>Logic.Xor || slot>groupStart+1 && op.Kind!=code[i-1].Kind))
                        throw new InvalidDataException("Invalid instruction");
                    if(remaining>0) remaining--;
                }
                code[i]=op;
            }
            if(remaining!=0 || word!=groups || slot!=size) throw new InvalidDataException();
            var outputs=new int[def.Source.OutputPins.Length];
            for(int i=0;i<outputs.Length;i++)
                if((uint)(outputs[i]=reader.ReadInt32())>=size) throw new InvalidDataException("Output slot");
            return new LogicBlock.Recipe { OriginalRanks=ranks,Size=size, Groups=groups, Code=code, Outputs=outputs, ViewSlots=viewSlots,
                Options=(Simulator.Pack,Simulator.Burst,LogicBlock.Simplify,LogicBlock.Fold,LogicBlock.Cse) };
        }

        internal void Save()
        {
            string tmp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
            try
            {
                using var body=new MemoryStream();
                using var writer=new BinaryWriter(body);
                writer.Write(0x534c444f);
                writer.Write(Format);
                writer.Write(ArtifactCache.Rules);
                writer.Write(def.Hash);
                void Write(int[] a)
                {
                    writer.Write(a.Length);
                    foreach(int i in a) writer.Write(i);
                }
                Write(def.Order);
                Write(def.Components);
                Write(def.Levels);
                foreach(var p in def.Ports) Write(p);
                foreach(var route in def.Routes) Write(route);
                Write(def.Bindings);
                var t=def.Table;
                writer.Write(t!=null);
                if(t!=null)
                {
                    writer.Write(t.values.Length);
                    writer.Write(t.values);
                    writer.Write(t.zMasks!=null);
                    if(t.zMasks!=null) { writer.Write(t.zMasks.Length); writer.Write(t.zMasks); }
                    writer.Write(t.directOp??"");
                    if(t.startupEvents!=null)
                        foreach(var row in t.startupEvents) foreach(uint value in row) writer.Write(value);
                }
                var recipe=def.Recipe;
                writer.Write(recipe!=null);
                if(recipe!=null)
                {
                    writer.Write(recipe.Size);
                    writer.Write(recipe.Groups);
                    writer.Write(recipe.Code.Length);
                    Write(recipe.OriginalRanks??Array.Empty<int>());
                    Write(recipe.ViewSlots);
                    foreach(var op in recipe.Code)
                    {
                        writer.Write((byte)op.Kind);
                        writer.Write(op.A); writer.Write(op.B); writer.Write(op.Dest);
                        writer.Write(op.Shift); writer.Write(op.Mask);
                    }
                    foreach(int slot in recipe.Outputs) writer.Write(slot);
                }
                writer.Flush();
                if(body.Length>Limit-32) return;
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                using var sha=SHA256.Create();
                body.Position=0;
                var hash=sha.ComputeHash(body);
                using(var output=File.Create(tmp))
                {
                    output.Write(hash,0,hash.Length);
                    body.WriteTo(output);
                }
                if(File.Exists(path)) File.Replace(tmp,path,null);
                else File.Move(tmp,path);
                // A reader racing either rename sees the old or new pair,
                // or a mismatch and safely recompiles from source.
                if(recipe!=null)
                {
                    File.WriteAllBytes(tmp,hash);
                    if(File.Exists(Receipt)) File.Replace(tmp,Receipt,null);
                    else File.Move(tmp,Receipt);
                }
            }
            catch(Exception e) when(Recoverable(e)) { Simulator.CacheWarning=e.Message; }
            finally { try { File.Delete(tmp); } catch(Exception e) when(Recoverable(e)) {} }
        }
    }
}
