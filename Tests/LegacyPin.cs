using System;
using DLS.Simulation;

// Compile twice, against the old field and the ref property, then execute
// both unchanged images using the new DLS.dll via MONO_PATH.
public static class LegacyPin
{
    static void Invert(ref uint value) { value ^= 0xff; }
    public static int Main()
    {
        var pin = new SimPin(1,true,new SimChip(),8);
        pin.State=0x00ab0034;
        Invert(ref pin.State);
        Console.WriteLine("State={0:x8} Assembly={1}",pin.State,typeof(SimPin).Assembly.Location);
        return pin.State==0x00ab00cb ? 0 : 1;
    }
}
