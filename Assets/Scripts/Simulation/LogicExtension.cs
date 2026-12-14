using System;

namespace DLS.Simulation
{
    [Flags]
    public enum LogicEffects
    {
        None=0, State=1, Time=2, ExternalInput=4, OutputEffect=8, Random=16, Delay=32
    }

    // Bit k identifies port k. A contract outside the supported range is
    // still executable by the ordered compatibility path.
    public enum LogicZPolicy { Unknown, Preserve, Consume, Produce }
    [UnityEngine.Scripting.Preserve]
    public sealed class LogicContract
    {
        public const int Version=2;
        public readonly ulong Reads, Writes;
        public readonly int StateAbi, DelayTicks;
        public readonly LogicEffects Effects;
        public readonly LogicZPolicy Z;
        [UnityEngine.Scripting.Preserve]
        public LogicContract(ulong reads,ulong writes,LogicEffects effects,LogicZPolicy z,
            int stateAbi=0,int delayTicks=0)
        {
            Reads=reads; Writes=writes; Effects=effects; Z=z;
            StateAbi=stateAbi; DelayTicks=delayTicks;
        }
        internal bool Supports(int inputs,int outputs) =>
            inputs<=64 && outputs<=64 && (inputs==64 || (Reads>>inputs)==0) &&
            Writes==(outputs==64 ? ulong.MaxValue : (1UL<<outputs)-1) &&
            Z is LogicZPolicy.Preserve or LogicZPolicy.Consume or LogicZPolicy.Produce &&
            ((int)Effects & ~63)==0 && StateAbi>=0 && ((Effects&LogicEffects.State)!=0)==(StateAbi>0) &&
            DelayTicks>=0 && ((Effects&LogicEffects.Delay)!=0)==(DelayTicks>0);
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
        public readonly LogicContract Contract;
        [UnityEngine.Scripting.Preserve]
        public LogicExtension(Action<SimChip,long> execute,string implementationVersion,LogicContract contract)
            : this(execute,implementationVersion,LogicContract.Version,
                  (contract ?? throw new ArgumentNullException(nameof(contract))).Effects)
            => Contract=contract;
        public LogicExtension(Action<SimChip,long> execute,string implementationVersion,
            int contractVersion=0,LogicEffects effects=LogicEffects.None)
        {
            Execute=execute ?? throw new ArgumentNullException(nameof(execute));
            if(string.IsNullOrEmpty(implementationVersion)) throw new ArgumentException(nameof(implementationVersion));
            ImplementationVersion=implementationVersion;
            ContractVersion=contractVersion;
            Effects=effects;
        }

        internal bool Known(SimChip chip) => Contract?.Supports(chip.InputPins.Length,chip.OutputPins.Length)==true;
        internal bool NeedsTick(SimChip chip) => !Known(chip) || Effects!=LogicEffects.None;
        internal bool Ordered(SimChip chip) => !Known(chip) || (Effects & LogicEffects.Random)!=0;
    }
}
