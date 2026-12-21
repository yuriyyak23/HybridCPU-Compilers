#if HARDWAREBRIDGE_TESTS
// Isolated production contract test host.
internal static class BridgeIndexV2TestHost
{
    public static int Main(string[] args)
    {
        try
        {
            if (args is ["--codec-contracts"])
            {
                BridgeIndexV2Tests.Run();
                return 0;
            }
            if (args.Length == 1 && args[0] == "--capture-contracts")
            {
                CoreCSharpHlsRequestV2Tests.Run();
                return 0;
            }
            if (args.Length != 0) throw new ArgumentException("Unknown test host arguments.");
            BridgeIndexV2Tests.Run();
            CoreCSharpHlsRequestV2Tests.Run();
            BridgeV2OwnedWorkspaceTests.Run();
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine("FAIL: HB-INT-03 isolated contract tests: " + error);
            return 1;
        }
    }
}
#endif
