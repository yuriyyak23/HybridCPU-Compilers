internal static class CoreHlsRequestTestHost
{
    public static int Main()
    {
        try
        {
            CoreCSharpHlsRequestV2Tests.Run();
            CoreHlsSdkProjectCaptureAdapterV1Tests.Run();
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
    }
}
