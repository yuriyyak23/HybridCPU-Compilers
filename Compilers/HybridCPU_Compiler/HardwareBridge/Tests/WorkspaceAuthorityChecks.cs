using System.Security.Cryptography;
using HybridCPU.Compiler.HardwareBridge.SourceSnapshot;
using static HybridCPU.Compiler.HardwareBridge.SourceSnapshot.WorkspaceAuthorityProtocol;

internal static class WorkspaceAuthorityChecks
{
    public static void Main()
    {
        string directory = Directory.CreateTempSubdirectory("hb-journal-").FullName;
        string slot = new('a', 64), path = Path.Combine(directory, slot + ".head");
        string state = Path.Combine(directory, "test-state"), client = Path.Combine(directory, "test-client");
        byte[] secret = RandomNumberGenerator.GetBytes(32);
        try
        {
            File.WriteAllBytes(state, RandomNumberGenerator.GetBytes(32));
            File.WriteAllBytes(client, secret);
            using (new AuthorityStore(slot, directory, state, true)) { }
            AuthorityStore Open() => new(slot, directory, client, false, stateKeyFile: state,
                journalMode: true, serving: true);
            byte[] Message(AuthorityHead? expected, string? next) =>
                Sign(new AuthorityRequest(slot, new string('b', 64), expected, next), secret);
            AuthorityHead? Read(AuthorityStore store) =>
                Verify<AuthorityReply>(store.Exchange(Message(null, null))!, secret).Head;
            byte[] first, second;
            AuthorityHead latest;
            using (var store = Open())
            {
                var cas = Message(null, new string('c', 64));
                int successes = 0;
                Parallel.For(0, 8, _ =>
                {
                    if (store.Exchange(cas) is not null) Interlocked.Increment(ref successes);
                });
                if (successes != 1 || Read(store)?.Generation != 1)
                    throw new InvalidOperationException("Concurrent CAS did not select one writer.");
                first = File.ReadAllBytes(path);
                if (store.Exchange(Message(Read(store), new string('d', 64))) is null) throw new InvalidOperationException();
                second = File.ReadAllBytes(path);
                if (store.Exchange(Message(Read(store), new string('e', 64))) is null) throw new InvalidOperationException();
                latest = Read(store)!;
                cas[0] ^= 1;
                Refuse(() => store.Exchange(cas));
                Refuse(() => store.RekeyState(client));
            }
            File.WriteAllBytes(path, second);
            using (var recovered = Open())
                if (Read(recovered) != latest) throw new InvalidOperationException("Interrupted commit was lost.");
            string middle = path + ".0000000000000000002.generation";
            byte[] archived = File.ReadAllBytes(middle);
            File.Delete(middle);
            Refuse(() => Open().Dispose());
            File.WriteAllBytes(middle, archived);
            File.WriteAllBytes(path, first);
            Refuse(() => Open().Dispose());
            File.WriteAllBytes(path, second);
            string record = path + ".0000000000000000003.generation";
            byte[] bytes = File.ReadAllBytes(record);
            bytes[^1] ^= 1;
            File.WriteAllBytes(record, bytes);
            Refuse(() => Open().Dispose());
            Console.WriteLine("Local journal CAS, recovery, rollback, tamper and rekey checks PASS");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secret);
            Directory.Delete(directory, recursive: true);
        }
    }

    private static void Refuse(Action action)
    {
        try { action(); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException("Expected authority refusal.");
    }
}
