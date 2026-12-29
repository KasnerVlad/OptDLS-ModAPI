#if SIM_TEST || UNITY_EDITOR
using System;
using System.IO;
using System.Linq;
using DLS.Description;
using DLS.Game;

namespace DLS.Simulation
{
    internal sealed partial class EventPlan
    {
        internal int RouteEdges => routes?.Sum(path=>path?.Length??0)??0;
    }

    public static partial class SimulationTests
    {
        static void VerifyRoutes145()
        {
            bool native=Simulator.Native,tables=Simulator.UseTables,compiled=EventPlan.CompiledRoutes,
                 shortcuts=EventPlan.ShortRoutes;
            var previous=Simulator.Model;
            var audio=new SimAudio();
            using var log=new StreamWriter(folder+"/route-check.csv"){AutoFlush=true};
            log.WriteLine("depth,model,case,mode,ticks,edges,hash,pcg");
            try
            {
                // Exercise the hierarchy itself, including ports which a pure
                // top-level native block or a truth table would otherwise hide.
                Simulator.Native=Simulator.UseTables=false;
                foreach(int depth in new[]{1,2,8,32})
                foreach(string scenario in new[]{"straight","fork","cycle","conflict","edit"})
                {
                    var c=new Circuit();
                    var data=c.Input();
                    var enable=c.Input();
                    var inv=c.Gate("NAND",data,enable);
                    c.Output(inv);
                    if(scenario=="fork") c.Output(c.Gate("NAND",inv,enable));
                    var desc=c.Description("delivery core");
                    var lib=library.Snapshot(desc);
                    lib.CacheDirectory=null;
                    for(int level=1;level<=depth;level++)
                    {
                        c=new Circuit();
                        data=c.Input();
                        enable=c.Input();
                        var first=new PinAddress(901,desc.OutputPins[0].ID);
                        c.Wire(level==depth && scenario=="cycle" ? first : data,
                               new PinAddress(901,desc.InputPins[0].ID));
                        c.Wire(enable,new PinAddress(901,desc.InputPins[1].ID));
                        var result=c.Output(first);
                        if(scenario=="fork") c.Output(new PinAddress(901,desc.OutputPins[1].ID));
                        if(scenario=="conflict" && level==depth) c.Wire(data,result);
                        var parent=c.Description("layer "+level);
                        parent.SubChips=new[]{new SubChipDescription{ID=901,Name=desc.Name}};
                        lib.NotifyChipSaved(parent);
                        desc=parent;
                    }
                    foreach(var model in new[]{PropagationModel.SimpleDLS,PropagationModel.Snapshot})
                    {
                        var expected=new ulong[128];
                        var scheduled=new ulong[expected.Length];
                        for(int mode=0;mode<3;mode++)
                        {
                            Simulator.Reset(41);
                            Simulator.Model=model;
                            EventPlan.ShortRoutes=mode!=0;
                            EventPlan.CompiledRoutes=mode==2;
                            var root=Simulator.BuildSimChip(desc,lib);
                            var owner=root;
                            for(int j=0;j<depth/2;j++) owner=owner.GetSubChipFromID(901);
                            var child=owner.GetSubChipFromID(901);
                            var link=new PinAddress(901,child.InputPins[0].ID);
                            var a=new PinAddress(owner.InputPins[0].ID,0);
                            var b=new PinAddress(owner.InputPins[1].ID,0);
                            int edges=0;
                            ulong trace=1;
                            for(int t=0;t<expected.Length;t++)
                            {
                                if(scenario=="edit" && (t==45 || t==77))
                                {
                                    Simulator.RemoveConnection(owner,t==45?a:b,link);
                                    Simulator.AddConnection(owner,t==45?b:a,link);
                                    Simulator.ApplyModifications();
                                }
                                root.InputPins[0].State=t%5==3?0xffff0000u:(uint)(t&1);
                                root.InputPins[1].State=(uint)((t/3)&1);
                                Simulator.RunSimulationStep(root,null,audio);
                                var plan=Simulator.Plan;
                                if(t==8) edges=plan.RouteEdges;
                                if(t%11<4)
                                {
                                    var view=root;
                                    for(int j=0;j<depth;j++)
                                    {
                                        plan.RestoreVisible(view);
                                        view=view.GetSubChipFromID(901);
                                    }
                                    plan.RestoreVisible(view);
                                }
                                if(scenario=="edit" && t>=45)
                                {
                                    var sender=owner.InputPins[t<77?1:0];
                                    Check(child.InputPins[0].latestSourceID==sender.ID &&
                                          child.InputPins[0].State==sender.State,"stale route "+depth+"/"+model+"/"+t);
                                }
                                ulong state=Digest(root,31)^Simulator.Pcg;
                                trace=(trace^state)*1099511628211UL;
                                if(mode==0) expected[t]=state;
                                else Check(expected[t]==state,$"delivery {depth}/{scenario}/{model}/{mode}/{t}");
                                if(mode==1) scheduled[t]=plan.ActiveDigest(state);
                                if(mode==2) Check(scheduled[t]==plan.ActiveDigest(state),
                                    $"delivery schedule {depth}/{scenario}/{model}/{t}");
                            }
                            if(mode!=2 || model==PropagationModel.Snapshot)
                                Check(edges==0,"route crossed fallback");
                            else if(depth>=8 && scenario=="straight")
                                Check(edges>0,"missing compiled path");
                            log.WriteLine($"{depth},{model},{scenario},{mode},{expected.Length},{edges},{trace:x16},{Simulator.Pcg}");
                        }
                    }
                }
            }
            finally
            {
                Simulator.Reset();
                EventPlan.CompiledRoutes=compiled;
                EventPlan.ShortRoutes=shortcuts;
                Simulator.Native=native;
                Simulator.UseTables=tables;
                Simulator.Model=previous;
            }
        }
    }
}
#endif
