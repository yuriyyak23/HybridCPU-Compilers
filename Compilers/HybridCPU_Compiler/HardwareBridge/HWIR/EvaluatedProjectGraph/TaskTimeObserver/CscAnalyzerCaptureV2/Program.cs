using System.Security.Cryptography;
using System.Text.Json;
namespace HardwareBridge.CscAnalyzerCaptureV2;
internal static class Program
{
 public static int Main(string[] args)
 {
  if(args.Length!=4||args[0]!="capture-retained-v2"){Console.Error.WriteLine("Usage: CscAnalyzerCaptureV2 capture-retained-v2 <input-manifest.json> <manifest-sha256> <new-output-directory>");return 64;}
  return RetainedCapture.Run(args[1],args[2],args[3]);
 }
}
