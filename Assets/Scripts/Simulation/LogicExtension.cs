using System;

namespace DLS.Simulation
{
    [Flags]
    public enum LogicEffects
    {
        None=0, State=1, Time=2, ExternalInput=4, OutputEffect=8, Random=16, Delay=32
    }

    // Callbacks run only on the simulation thread. They may access their own
    // input pins, output pins and InternalState. A missing/unknown contract
    // cannot opt in to any skipped invocation or reordering.
    public sealed class LogicExtension
    {
        public readonly int ContractVersion;
        public readonly string ImplementationVersion;
        public readonly LogicEffects Effects;
        public readonly Action<SimChip,long> Execute;
        public LogicExtension(Action<SimChip,long> execute,string implementationVersion,
            int contractVersion=0,LogicEffects effects=LogicEffects.None)
        {
            Execute=execute ?? throw new ArgumentNullException(nameof(execute));
            if(string.IsNullOrEmpty(implementationVersion)) throw new ArgumentException(nameof(implementationVersion));
            ImplementationVersion=implementationVersion;
            ContractVersion=contractVersion;
            Effects=effects;
        }

        internal bool NeedsTick => ContractVersion!=1 || Effects!=LogicEffects.None;
        internal bool Ordered => ContractVersion!=1 || (Effects & LogicEffects.Random)!=0;
    }
}
