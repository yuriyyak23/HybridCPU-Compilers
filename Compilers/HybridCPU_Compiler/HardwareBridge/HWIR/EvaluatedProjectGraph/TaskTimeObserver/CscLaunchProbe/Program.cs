namespace HardwareBridge.CscLaunchProbe;

internal static class Program
{
    public static int Main(string[] args)
    {
        using var cancellation = new CancellationTokenSource();
        ConsoleCancelEventHandler cancelHandler = (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            cancellation.Cancel();
        };
        Console.CancelKeyPress += cancelHandler;
        try { return HybridCPU.Compiler.HardwareBridge.CSharpCapture.CoreHlsCaptureEngineV1
                .RunCscCapture(args, cancellation.Token); }
        finally { Console.CancelKeyPress -= cancelHandler; }
    }
}
