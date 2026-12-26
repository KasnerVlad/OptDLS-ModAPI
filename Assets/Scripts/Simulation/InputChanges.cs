using System;
using DLS.Game;
using DLS.Kernel;

namespace DLS.Simulation
{
    // Owned by Project.Boundary. Keep the public PlayerInputState field for
    // legacy writers. Observe it at the end of every UI transaction.
    internal sealed class InputChanges
    {
        DevPinInstance[] pins;
        uint[] levels;
        ulong[] dirty;
        int[] active;
        int count;
        internal long Reads, Copies;
        internal long Revision { get; private set; }
        internal long DeliveredRevision { get; private set; }

        internal void Sample(DevPinInstance[] inputs)
        {
            if(inputs==null) return;
            bool changed=pins!=inputs;
            if(changed && pins!=null && pins.Length==inputs.Length)
            {
                // A child edit invalidates the editor's cached array even
                // when it still contains precisely the same input objects.
                changed=false;
                for(int i=0;i<inputs.Length;i++)
                    if(pins[i]!=inputs[i]) { changed=true; break; }
                if(!changed) pins=inputs;
            }
            if(changed)
            {
                pins=inputs;
                levels=new uint[inputs.Length];
                dirty=new ulong[(inputs.Length+63)/64];
                active=new int[dirty.Length];
                count=0;
            }
            Reads+=pins.Length;
            for(int i=0;i<pins.Length;i++)
            {
                uint value=pins[i].Pin.PlayerInputState;
                if(value==levels[i]) continue;
                changed=true;
                levels[i]=value;
                int word=i>>6;
                if(dirty[word]==0) active[count++]=word;
                dirty[word]|=1UL<<(i&63);
            }
            if(changed) Revision++;
        }

        internal void Apply(DevPinInstance[] inputs,SimPin[] dest,bool full)
        {
            if(pins!=inputs || full)
            {
                Sample(inputs);
                for(int i=0;i<dest.Length;i++) dest[i].State=levels[i];
                Copies+=dest.Length;
                while(count>0) dirty[active[--count]]=0;
                DeliveredRevision=Revision;
                return;
            }
            if(DeliveredRevision==Revision) return;
            while(count>0)
            {
                int word=active[--count];
                ulong bits=dirty[word];
                dirty[word]=0;
                while(bits!=0)
                {
                    int index=word*64+Tree64.FirstBit(bits);
                    dest[index].State=levels[index];
                    Copies++;
                    bits&=bits-1;
                }
            }
            DeliveredRevision=Revision;
        }
    }
}
