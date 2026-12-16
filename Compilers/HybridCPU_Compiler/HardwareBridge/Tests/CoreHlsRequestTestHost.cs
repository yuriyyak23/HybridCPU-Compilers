internal static class CoreHlsRequestTestHost
{
    public static int Main(string[] args)
    {
        try
        {
            if (args is ["--snapshot-store"])
            {
                CoreCSharpHlsRequestV2Tests.Run(snapshotOnly: true);
                Console.WriteLine("Snapshot store and concurrent lease revocation PASS");
                return 0;
            }
            if (args.Length != 0) throw new ArgumentException("Expected --snapshot-store or no arguments.");
            CoreHlsCaptureProjectGraphChecks.Run();
            CoreCSharpHlsRequestV2Tests.Run();
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
    }
}
