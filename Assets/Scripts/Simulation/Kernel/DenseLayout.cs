using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Mathematics;

namespace DLS.Kernel
{
    public sealed unsafe partial class NativeLogic
    {
        // Zero uses the original scalar interpreter. A width of one tests
        // the split operand arrays alone. Wider groups consist of uint4 tiles
        // plus a scalar tail, with no mandatory CPU-specific instructions.
        public static int DenseWidth=System.Array.IndexOf(System.Environment.GetCommandLineArgs(),"-scalarLayout")<0 ? 16 : 0;
        NativeArray<int> left,right;
        NativeArray<byte> run;
        public int VectorLanes { get; private set; }
        public int DirectReads { get; private set; }
        public int SharedReads { get; private set; }

        void BuildLayout(Instruction[] ops)
        {
            if(DenseWidth==0 || groups.IsCreated || count<1024) return;
            left=new NativeArray<int>(count,Allocator.Persistent);
            right=new NativeArray<int>(count,Allocator.Persistent);
            run=new NativeArray<byte>(count,Allocator.Persistent);
            for(int i=0;i<count;i++)
            {
                left[i]=ops[i].A;
                right[i]=ops[i].B;
            }
            for(int i=0;i<count;)
            {
                var first=ops[i];
                int n=0;
                while(first.Kind<=Logic.Xor && n<16 && n<DenseWidth && i+n<count)
                {
                    var op=ops[i+n];
                    if(op.Kind!=first.Kind || op.Dest!=first.Dest+n || op.A>=first.Dest || op.B>=first.Dest) break;
                    n++;
                }
                n=n>=16?16:n>=8?8:n>=4?4:1;
                if(n>1)
                {
                    int Route(NativeArray<int> slots)
                    {
                        bool same=true,linear=true;
                        int start=slots[i];
                        for(int j=1;j<n;j++)
                        {
                            same &= slots[i+j]==start;
                            linear &= slots[i+j]==start+j;
                        }
                        if(same) { SharedReads+=n; return 1; }
                        if(linear) { DirectReads+=n; return 2; }
                        return 0;
                    }
                    run[i]=(byte)(n/4 | Route(left)<<3 | Route(right)<<5);
                    VectorLanes+=n;
                }
                i+=n;
            }
        }

        static uint4 Read4(int* slots,int route,uint* values)
        {
            if(route==1) return new uint4(values[*slots]);
            if(route==2) return *(uint4*)(values+*slots);
            return new uint4(values[slots[0]],values[slots[1]],values[slots[2]],values[slots[3]]);
        }

        static void Dense(Instruction* ops,int length,uint* values,Frontier* layout)
        {
            for(int i=0;i<length;)
            {
                int info=layout->Runs[i];
                var op=ops[i];
                if(info==0)
                {
                    values[op.Dest]=op.Compute(values[layout->Left[i]],values[layout->Right[i]]);
                    i++;
                    continue;
                }
                int n=4*(info&7);
                for(int j=0;j<n;j+=4)
                {
                    uint4 a=Read4(layout->Left+i+j,(info>>3)&3,values);
                    uint4 b=Read4(layout->Right+i+j,info>>5,values);
                    uint4 result=op.Kind switch
                    {
                        Logic.Nand=>~(a&b), Logic.Not=>~a, Logic.And=>a&b,
                        Logic.Or=>a|b, _=>a^b
                    };
                    *(uint4*)(values+op.Dest+j)=result & 1u;
                }
                i+=n;
            }
        }
    }
}
