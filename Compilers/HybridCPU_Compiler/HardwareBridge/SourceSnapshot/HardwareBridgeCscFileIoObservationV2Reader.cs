using System.Runtime.CompilerServices;
using HybridCPU.Compiler.HardwareBridge.SourceSnapshot;

// Keep the Companion assembly's original observation API available to existing callers.
[assembly: TypeForwardedTo(typeof(HardwareBridgeCscFileIoObservationV2Reader))]
[assembly: TypeForwardedTo(typeof(HardwareBridgeCscFileIoExpectedInputV2))]
[assembly: TypeForwardedTo(typeof(HardwareBridgeCscFileIoExpectedPinsV2))]
[assembly: TypeForwardedTo(typeof(HardwareBridgeCscFileIoObservedInputV2))]
[assembly: TypeForwardedTo(typeof(HardwareBridgeCscFileIoObservationResultV2))]

