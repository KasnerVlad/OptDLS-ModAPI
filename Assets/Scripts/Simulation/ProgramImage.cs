using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;

namespace DLS.Simulation
{
    // Portable linked definition image. Only data and local indices are
    // persisted. Native instructions are always rebuilt from verified sources.
    internal sealed class ProgramImage
    {
        const int Format=1, Limit=32*1024*1024;
        readonly string path;
        readonly Definition def;
        internal static int Hits;
        internal ProgramImage(string directory,Definition def)
        {
            this.def=def;
            path=Path.Combine(directory,"Compiled","Programs",def.Hash+".bin");
        }

        static bool Recoverable(Exception e) => e is IOException or UnauthorizedAccessException or
            ArgumentException or OverflowException or NotSupportedException or FormatException;

        internal bool TryLoad()
        {
            if(!File.Exists(path)) return false;
            try
            {
                using var file=File.OpenRead(path);
                if(file.Length<64 || file.Length>Limit) return false;
                using var reader=new BinaryReader(file);
                byte[] hash=reader.ReadBytes(32), body=reader.ReadBytes((int)file.Length-32);
                using var sha=SHA256.Create();
                if(!hash.SequenceEqual(sha.ComputeHash(body))) return false;
                using var data=new BinaryReader(new MemoryStream(body,false));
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
                foreach(var p in def.Ports) Verify(p);
                var routes=new int[def.Routes.Length][];
                for(int i=0;i<routes.Length;i++) routes[i]=Verify(def.Routes[i]);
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
                if(data.BaseStream.Position!=data.BaseStream.Length) return false;
                def.Table=t;
                def.Order=order;
                def.Routes=routes;
                Hits++;
                return true;
            }
            catch(Exception e) when(Recoverable(e) || e is InvalidDataException) { return false; }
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
            }
            catch(Exception e) when(Recoverable(e)) { Simulator.CacheWarning=e.Message; }
            finally { try { File.Delete(tmp); } catch(Exception e) when(Recoverable(e)) {} }
        }
    }
}
