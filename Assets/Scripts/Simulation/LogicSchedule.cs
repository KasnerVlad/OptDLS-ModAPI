using System;
using DLS.Kernel;

namespace DLS.Simulation
{
    // Only LogicBlock's single-assignment, effect-free graph enters here.
    // Stable counting sort by (dependency level, opcode) keeps ties in
    // source order. The rank map indexes the unwrapped scalar instructions.
    internal static class LogicSchedule
    {
        internal static bool Reorder=Array.IndexOf(Environment.GetCommandLineArgs(),"-originalOrder")<0;
        internal static int PackWidth=64;

        internal static int[] Sort(Instruction[] code,int first,int[] outputs,int[] views)
        {
            const int kinds=(int)Logic.Constant+1;
            int size=checked(first+code.Length);
            var depth=new int[size];
            int height=0;
            for(int i=0;i<code.Length;i++)
            {
                var op=code[i];
                int d=i+first;
                if(op.Dest!=d || (uint)op.A>=d || (uint)op.B>=d || (int)op.Kind>=kinds)
                    return null;
                height=Math.Max(height,depth[d]=1+Math.Max(depth[op.A],depth[op.B]));
            }
            var starts=new int[checked((height+1)*kinds)];
            int Key(int i) => depth[first+i]*kinds+(int)code[i].Kind;
            for(int i=0;i<code.Length;i++) starts[Key(i)]++;
            int at=0;
            for(int i=0;i<starts.Length;i++)
            {
                int count=starts[i];
                starts[i]=at;
                at+=count;
            }
            int[] ranks=new int[code.Length];
            for(int i=0;i<code.Length;i++) ranks[starts[Key(i)]++]=i;
            var result=new Instruction[code.Length];
            // Reuse the depth buffer for old slot -> new slot.
            for(int i=0;i<first;i++) depth[i]=i;
            for(int i=0;i<code.Length;i++)
            {
                var op=code[ranks[i]];
                op.A=depth[op.A];
                op.B=depth[op.B];
                depth[op.Dest]=i+first;
                op.Dest=i+first;
                result[i]=op;
            }
            Array.Copy(result,code,code.Length);
            for(int i=0;i<outputs.Length;i++) outputs[i]=depth[outputs[i]];
            for(int i=0;i<views.Length;i++) views[i]=depth[views[i]];
            return ranks;
        }

        internal static int Width(int ready)
        {
            int limit=Math.Min(ready,PackWidth);
            return limit>=64 ? 64 : limit>=32 ? 32 : limit>=16 ? 16 : limit>=8 ? 8 : limit;
        }
    }
}
