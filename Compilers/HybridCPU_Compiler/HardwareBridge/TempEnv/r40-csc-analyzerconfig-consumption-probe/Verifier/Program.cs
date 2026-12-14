using System.Reflection;

if (args.Length != 2)
    throw new ArgumentException("Expected <compiled-assembly> <expected-nonce>.");
Assembly assembly = Assembly.LoadFile(Path.GetFullPath(args[0]));
string? constant = assembly.GetType("ProbeOutput.ConfigValue")?.GetField("Value")?.GetRawConstantValue() as string;
string? returned = assembly.GetType("Consumer")?.GetMethod("Read")?.Invoke(null, null) as string;
if (constant != args[1] || returned != args[1])
    throw new InvalidDataException($"Analyzer-config consumption mismatch: constant={constant}; return={returned}.");
Console.WriteLine($"independent_output_verification=PASS; constant={constant}; return={returned}");
