internal static class CoreHlsRequestTestHost
{
    public static int Main()
    {
        try
        {
            CoreHlsCaptureProjectGraphChecks.Run();
            CoreCSharpHlsRequestV2Tests.Run();
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
    }
}
