using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;

namespace DLS.Simulation
{
    internal sealed partial class ProgramImage
    {
        internal static int GraphHits,GraphBuilds;
        // The definition graph and the linked rank graph use separate keys.
        // A valid partition has a strictly ordered condensation and paths in
        // both directions between each member and its representative.
        internal int[] BindComponents(List<int>[] edges,int[] layout,Action checkpoint)
        {
            string file=layout==null?Path.ChangeExtension(path,"scc"):LayoutPath;
            int n=edges.Length;
            long length=44L+16L*n;
            foreach(var row in edges) length+=row.Count*4L;
            if(length>Limit) return DefinitionCompiler.Components(edges);
            int[] topo=new int[n];
            try
            {
                if(File.Exists(file) && new FileInfo(file).Length==length)
                {
                    using var reader=new BinaryReader(File.OpenRead(file));
                    using var sha=SHA256.Create();
                    var digest=reader.ReadBytes(32);
                    var bytes=reader.ReadBytes((int)length-32);
#if SIM_TEST
                    ReadBytes+=digest.Length+bytes.Length;
#endif
                    if(!digest.SequenceEqual(sha.ComputeHash(bytes))) throw new InvalidDataException();
                    using var r=new BinaryReader(new MemoryStream(bytes,false));
                    if(r.ReadInt32()!=0x53434344 || r.ReadInt32()!=Format || r.ReadInt32()!=n)
                        throw new InvalidDataException();
                    var ids=new int[n];
                    for(int i=0;i<n;i++)
                    {
                        if((i&1023)==0) checkpoint?.Invoke();
                        if(r.ReadInt32()!=(layout?[i]??i) || (uint)(ids[i]=r.ReadInt32())>=n ||
                           (uint)(topo[i]=r.ReadInt32())>=n || r.ReadInt32()!=edges[i].Count)
                            throw new InvalidDataException();
                        foreach(int j in edges[i]) if(r.ReadInt32()!=j) throw new InvalidDataException();
                    }
                    if(Validate(edges,ids,topo,checkpoint))
                    {
                        GraphHits++;
                        return ids;
                    }
                }
            }
            catch(Exception e) when(Recoverable(e) || e is InvalidDataException) { }
            GraphBuilds++;
            Array.Clear(topo,0,n);
            var result=DefinitionCompiler.Components(edges,topo);
            string tmp=file+"."+Guid.NewGuid().ToString("N")+".tmp";
            try
            {
                using var body=new MemoryStream((int)length-32);
                using var w=new BinaryWriter(body);
                w.Write(0x53434344); w.Write(Format); w.Write(n);
                for(int i=0;i<n;i++)
                {
                    if((i&1023)==0) checkpoint?.Invoke();
                    w.Write(layout?[i]??i); w.Write(result[i]); w.Write(topo[i]); w.Write(edges[i].Count);
                    foreach(int j in edges[i]) w.Write(j);
                }
                Directory.CreateDirectory(Path.GetDirectoryName(file));
                using var sha=SHA256.Create();
                var hash=sha.ComputeHash(body.GetBuffer(),0,(int)body.Length);
                using(var output=File.Create(tmp)) { output.Write(hash,0,hash.Length); body.WriteTo(output); }
                if(File.Exists(file)) File.Replace(tmp,file,null);
                else File.Move(tmp,file);
            }
            catch(Exception e) when(Recoverable(e)) { Simulator.CacheWarning=e.Message; }
            finally { try { File.Delete(tmp); } catch(Exception e) when(Recoverable(e)) {} }
            return result;
        }

        static bool Validate(List<int>[] edges,int[] ids,int[] topo,Action checkpoint)
        {
            int n=ids.Length;
            var incoming=new List<int>[n];
            var roots=new HashSet<int>();
            for(int i=0;i<n;i++)
            {
                if((i&1023)==0) checkpoint?.Invoke();
                int a=ids[i];
                if(ids[a]!=a) return false;
                if(a!=i) roots.Add(a);
                foreach(int j in edges[i])
                {
                    if(j==n) continue; // definition boundary
                    int b=ids[j];
                    if(a!=b) { if(topo[a]>=topo[b]) return false; }
                    else if(i!=j) (incoming[j]??=new List<int>()).Add(i);
                }
            }
            if(roots.Count==0) return true;
            var pending=new Stack<int>();
            var visited=new byte[n];
            for(byte pass=1;pass<=2;pass++)
            {
                var links=pass==1?edges:incoming;
                foreach(int root in roots)
                {
                    pending.Push(root);
                    while(pending.Count!=0)
                    {
                        int i=pending.Pop();
                        if(visited[i]==pass) continue;
                        visited[i]=pass;
                        if(links[i]==null) continue;
                        foreach(int j in links[i]) if(j<n && ids[j]==root) pending.Push(j);
                    }
                }
                for(int i=0;i<n;i++) if(ids[i]!=i && visited[i]!=pass) return false;
            }
            return true;
        }
    }
}
