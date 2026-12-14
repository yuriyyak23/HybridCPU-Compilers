using System;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HardwareBridge.CscLaunchProbe.RealGeneratorFixture;

public sealed record FixturePayload(string Name, int Sequence);

[JsonSerializable(typeof(FixturePayload))]
internal partial class FixtureJsonContext : JsonSerializerContext { }

internal static class Program
{
    private static void Main()
    {
        string json = JsonSerializer.Serialize(
            new FixturePayload("probe", 17), FixtureJsonContext.Default.FixturePayload);
        if (json != "{\"Name\":\"probe\",\"Sequence\":17}")
            throw new InvalidOperationException("Generated serializer returned an unexpected value.");
    }
}
