using System.Security.Cryptography;
using static HybridCPU.Compiler.HardwareBridge.SourceSnapshot.WorkspaceAuthorityProtocol;

namespace HybridCPU.Compiler.HardwareBridge.SourceSnapshot;

internal sealed class AuthorityStore : IDisposable
{
    private readonly FileStream gate;
    private readonly string path;
    private readonly byte[] secret;
    private readonly byte[]? previous;
    private readonly byte[] stateKey;
    private sealed record Backup(string Schema, string Slot, AuthorityHead Head);
    private const string BackupSchema = "circuitweave.workspace-authority.backup/v1";
    private readonly string slot;
    private readonly object sync = new();
    private bool commitFailed;
    private AuthorityHead? last;
    private readonly RemoteWorkspaceAuthority? journal;
    private readonly bool journalMode;
    // Per slot. ReadRecord bounds each authenticated record to 4096 bytes.
    // Never prune history to make space or infer a new trusted baseline.
    private const int MaxJournalRecords = 1 << 20;
    private int journalRecords;
    private sealed record JournalRecord(string Slot, AuthorityHead? Previous, AuthorityHead Head);

    internal AuthorityStore(string slot, string directory, string secretFile, bool initialize,
        string? previousSecretFile = null, string? stateKeyFile = null,
        string? recoveryFile = null, AuthorityHead? expected = null,
        RemoteWorkspaceAuthority? journal = null, bool journalMode = false, bool recoverFromJournal = false, AuthorityHead? journalBaseline = null,
        bool serving = false, bool backupPrimary = false)
    {
        if (!Digest(slot) || !Path.IsPathFullyQualified(directory) ||
            !Path.IsPathFullyQualified(secretFile) || !Directory.Exists(directory))
            throw new InvalidDataException("Expected a slot digest, private state directory and absolute secret path.");
        for (DirectoryInfo? d = new(directory); d is not null; d = d.Parent)
            if (d.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException("Redirected authority directory.");
        if (!OperatingSystem.IsWindows() && (File.GetUnixFileMode(directory) &
            (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0)
            throw new InvalidDataException("Authority directory must be private.");
        this.slot = slot;
        this.journal = journal;
        this.journalMode = journalMode;
        if (journalMode && journal is not null || recoverFromJournal && journal is null)
            throw new InvalidDataException("Invalid independent journal configuration.");
        path = Path.Combine(directory, slot + ".head");

        string lockPath = path + ".lock";
        if (new FileInfo(lockPath).LinkTarget is not null || new FileInfo(path).LinkTarget is not null)
            throw new InvalidDataException("Linked authority state.");
        gate = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try
        {
            if (previousSecretFile is not null && !Path.IsPathFullyQualified(previousSecretFile) ||
                stateKeyFile is not null && !Path.IsPathFullyQualified(stateKeyFile))
                throw new InvalidDataException("Expected absolute rotation key paths.");
            secret = Secret(secretFile);
            previous = previousSecretFile is null ? null : Secret(previousSecretFile);
            stateKey = stateKeyFile is null ? secret : Secret(stateKeyFile);
            if (journalMode && !initialize && journalBaseline is null &&
                (stateKeyFile is null || CryptographicOperations.FixedTimeEquals(stateKey, secret)))
                throw new InvalidDataException("The journal requires a separate state key.");
            if ((initialize || recoveryFile is not null) && RecordExists(path + ".role"))
                throw new InvalidDataException("A provisioned authority requires its configured recovery procedure.");
            if (previous is not null && (stateKeyFile is null ||
                CryptographicOperations.FixedTimeEquals(previous, secret) ||
                CryptographicOperations.FixedTimeEquals(stateKey, previous) ||
                CryptographicOperations.FixedTimeEquals(stateKey, secret)))
                throw new InvalidDataException("Credential overlap requires three distinct keys.");
            if (journal is null && (serving || initialize || recoveryFile is not null || journalBaseline is not null) &&
                RecordExists(path + ".advance"))
                throw new InvalidDataException("A prepared primary advance requires its independent journal.");
            if (journalBaseline is { } baseline)
            {
                if (!journalMode || baseline.Generation <= 0 || !Digest(baseline.Digest) || RecordExists(path))
                    throw new InvalidDataException("Expected an uninitialized journal and a trusted positive baseline.");
                string recordPath = RecordPath(baseline.Generation);
                if (Directory.EnumerateFiles(Path.GetDirectoryName(path)!, slot + ".head.*.generation")
                    .Any(file => !StringComparer.Ordinal.Equals(Path.GetFileName(file), Path.GetFileName(recordPath))))
                    throw new InvalidDataException("Journal storage already contains other generations.");
                if (!RecordExists(recordPath))
                    WriteRecord(recordPath, Sign(new JournalRecord(slot, null, baseline), stateKey),
                        false, syncDirectory: true);
                else if (ReadJournalRecord(baseline.Generation) != new JournalRecord(slot, null, baseline))
                    throw new InvalidDataException("Prepared journal baseline does not match.");
                WriteHead(baseline, false);
            }
            if (initialize)
            {
                if (HasJournalRecords())
                    throw new InvalidDataException("Existing generation records prevent initialization.");
                WriteHead(new AuthorityHead(0, slot), false);
            }
            if (recoveryFile is not null && HasJournalRecords())
                throw new InvalidDataException("Offline restore cannot overwrite an existing journal history.");
            if (recoveryFile is not null)
            {
                var backup = Verify<Backup>(ReadRecord(recoveryFile), stateKey);
                if (backup.Schema != BackupSchema || backup.Slot != slot || backup.Head != expected ||
                    expected is not { Generation: > 0 } || !Digest(expected.Digest))
                    throw new InvalidDataException("Recovery requires the independently confirmed latest head for this slot.");
                WriteHead(expected, false);
            }
            if ((serving || recoverFromJournal) && !journalMode && HasJournalRecords())
                throw new InvalidDataException("Journal history cannot be served as a primary or standalone authority.");
            if (backupPrimary)
            {
                if (journal is null || journalMode || HasJournalRecords() || RecordExists(path + ".advance"))
                    throw new InvalidDataException("A primary backup requires a reconciled replicated authority.");
                BindStorageRole(validateOnly: true);
            }
            if (serving || recoverFromJournal || journalBaseline is not null)
                BindStorageRole();
            if (recoverFromJournal)
            {
                // Never install a recovery head before authenticating a pending advance.
                var confirmed = journal!.Read() ?? throw new InvalidDataException("The journal has no confirmed generation.");
                var intent = ReadAdvance();
                if (intent is not null && confirmed != intent.Previous && confirmed != intent.Head)
                    throw new InvalidDataException("Journal recovery conflicts with the prepared advance.");
                WriteHead(confirmed, false);
            }
            last = ReadHead();
            if (journalMode) RecoverJournal(checkArchive: true);
            if (journal is not null) ReconcileJournal();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    // File.Exists also returns false for denied access and directories. Neither
    // permits enrollment, a role change, or ignoring a prepared advance.
    private static bool RecordExists(string filePath)
    {
        if (new FileInfo(filePath).LinkTarget is not null)
            throw new InvalidDataException("Linked authority record.");
        try
        {
            if ((File.GetAttributes(filePath) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new InvalidDataException("Expected a regular authority record.");
            return true;
        }
        catch (FileNotFoundException) { return false; }
    }

    private static byte[] ReadRecord(string filePath)
    {
        if (!RecordExists(filePath)) throw new FileNotFoundException("Missing authority record.", filePath);
        using var file = File.OpenRead(filePath);
        long length = file.Length;
        if (length is <= 32 or > 4096) throw new InvalidDataException("Invalid authority file size.");
        byte[] stored = new byte[(int)length];
        file.ReadExactly(stored);
        if (file.ReadByte() != -1) throw new InvalidDataException("Authority record grew while being read.");
        return stored;
    }

    private AuthorityHead? ReadHead()
    {
        var head = Verify<AuthorityHead>(ReadRecord(path), stateKey);
        if (head.Generation == 0 && head.Digest == slot) return null;
        if (head.Generation <= 0 || !Digest(head.Digest)) throw new InvalidDataException("Invalid authority head.");
        return head;
    }

    private void WriteHead(AuthorityHead head, bool replace) =>
        WriteRecord(path, Sign(head, stateKey), replace, syncDirectory: true);

    private void WriteRecord(string destination, byte[] bytes, bool replace, bool syncDirectory = false)
    {
        string pending = destination + "." + Guid.NewGuid().ToString("N");
        bool owned = false;
        try
        {
            using (var file = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                owned = true;
                file.Write(bytes);
                file.Flush(true);
            }
            InstallRecord(pending, destination, replace);
            owned = false;
            if (syncDirectory) SyncDirectory(destination);
        }
        finally { if (owned) File.Delete(pending); }
    }

    private void BindStorageRole(bool validateOnly = false)
    {
        string marker = path + ".role";
        string role = journalMode ? "journal" : journal is not null ? "replicated" : "standalone";
        if (RecordExists(marker))
        {
            string current;
            using (var roleFile = new FileStream(marker, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                long length = roleFile.Length;
                if (length is < 1 or > 32) throw new InvalidDataException("Invalid authority role.");
                Span<byte> roleBytes = stackalloc byte[(int)length];
                roleFile.ReadExactly(roleBytes);
                if (roleFile.ReadByte() != -1) throw new InvalidDataException("Authority role changed during read.");
                current = System.Text.Encoding.UTF8.GetString(roleBytes);
            }
            if (role == current) return;
            if (validateOnly || current != "standalone" || role != "replicated")
                throw new InvalidDataException("Authority requires its provisioned storage role.");
            WriteRecord(marker, System.Text.Encoding.UTF8.GetBytes(role), true, syncDirectory: true);
        }
        else if (role != "standalone")
        {
            if (validateOnly) throw new InvalidDataException("Provisioned authority role disappeared.");
            WriteRecord(marker, System.Text.Encoding.UTF8.GetBytes(role), false, syncDirectory: true);
        }
    }

    private bool HasJournalRecords() => Directory.EnumerateFiles(Path.GetDirectoryName(path)!,
        slot + ".head.*.generation").Any();

    private string RecordPath(long generation) =>
        path + "." + generation.ToString("D19", System.Globalization.CultureInfo.InvariantCulture) + ".generation";

    private JournalRecord ReadJournalRecord(long generation)
    {
        var record = Verify<JournalRecord>(ReadRecord(RecordPath(generation)), stateKey);
        if (record.Slot != slot || record.Head is null || record.Head.Generation != generation ||
            !Digest(record.Head.Digest))
            throw new InvalidDataException("Invalid journal record.");
        return record;
    }

    private void RecoverJournal(bool checkArchive = false)
    {
        // With the exclusive store lock, only a single generation can have been
        // flushed without its head. Never serve an intermediate rolled-back head.
        if (checkArchive)
        {
            long current = last?.Generation ?? 0;
            long limit = current == long.MaxValue ? current : current + 1;
            long first = long.MaxValue, highest = 0, count = 0;
            foreach (string file in Directory.EnumerateFiles(Path.GetDirectoryName(path)!, slot + ".head.*.generation"))
            {
                string suffix = Path.GetFileNameWithoutExtension(file)[(slot.Length + ".head.".Length)..];
                if (!long.TryParse(suffix, System.Globalization.NumberStyles.None,
                        System.Globalization.CultureInfo.InvariantCulture, out long number) ||
                    number <= 0 || number > limit || !StringComparer.Ordinal.Equals(file, RecordPath(number)))
                    throw new InvalidDataException("Journal history exceeds the recoverable head or has an invalid record name.");
                first = Math.Min(first, number);
                highest = Math.Max(highest, number);
                if (++count > MaxJournalRecords)
                    throw new InvalidDataException("Independent journal exceeds its recovery inventory limit.");
            }
            // Seeded journals can start above generation one. Only the seed
            // (or the first normal commit) has no predecessor.
            if (highest < current || count != 0 && highest - first + 1 != count)
                throw new InvalidDataException("Journal history is incomplete.");
            // Contiguous file names alone cannot establish ancestry. Authenticate the
            // complete chain once at startup, including cold records and a pending tail.
            AuthorityHead? previousHead = null;
            for (long offset = 0; offset < count; offset++)
            {
                var record = ReadJournalRecord(first + offset);
                if (offset == 0 && (record.Previous is not null || last is null && first != 1))
                    throw new InvalidDataException("Journal seed requires its provisioned head.");
                if (record.Previous != previousHead)
                    throw new InvalidDataException("Journal record has a stale or foreign predecessor.");
                previousHead = record.Head;
            }
            journalRecords = checked((int)count);
        }
        if (last is { } local && ReadJournalRecord(local.Generation).Head != local)
            throw new InvalidDataException("Journal head differs from its committed record.");
        if (last?.Generation == long.MaxValue) return;
        long generation = (last?.Generation ?? 0) + 1;
        JournalRecord? pending = null;
        try { pending = ReadJournalRecord(generation); }
        catch (FileNotFoundException) { }
        if (pending is null) return;
        if (pending.Previous != last)
            throw new InvalidDataException("Journal record does not extend the current head.");
        if (!checkArchive && ++journalRecords > MaxJournalRecords)
            throw new InvalidDataException("Unexpected journal record beyond the recovery limit.");
        commitFailed = true;
        WriteHead(pending.Head, true);
        last = pending.Head;
        commitFailed = false;
    }

    private JournalRecord? ReadAdvance()
    {
        JournalRecord intent;
        try { intent = Verify<JournalRecord>(ReadRecord(path + ".advance"), stateKey); }
        catch (FileNotFoundException) { return null; }
        if (intent.Slot != slot || intent.Head is null || !Digest(intent.Head.Digest) ||
            intent.Previous is { } prior && (prior.Generation <= 0 || !Digest(prior.Digest)) ||
            intent.Head.Generation != checked((intent.Previous?.Generation ?? 0) + 1))
            throw new InvalidDataException("Invalid prepared primary advance.");
        return intent;
    }

    private void ReconcileJournal(bool freshlyPrepared = false)
    {
        var confirmed = journal!.Read();
        string intentPath = path + ".advance";
        var intent = ReadAdvance();
        if (intent is null)
        {
            if (confirmed != last) throw new InvalidDataException("Journal divergence without a prepared primary advance.");
            return;
        }
        if (last != intent.Previous && last != intent.Head)
            throw new InvalidDataException("Invalid prepared primary advance.");
        // From here a failed acknowledgement, rename or directory flush
        // requires reopening the durable journal before serving another call.
        commitFailed = true;
        // A previous head cannot prove that the original request is no longer
        // in flight. Preserve the intent for explicit recovery instead of
        // issuing the trusted operation a second time.
        if (confirmed == intent.Previous && last == intent.Previous)
        {
            if (!freshlyPrepared)
                throw new IOException("Prepared advance is unconfirmed; independent recovery is required.");
            confirmed = journal.Advance(intent.Previous, Convert.FromHexString(intent.Head.Digest));
        }
        if (confirmed != intent.Head) throw new InvalidDataException("Independent journal differs from the prepared primary advance.");
        if (last != confirmed)
        {
            WriteHead(confirmed, true);
            last = confirmed;
        }
        File.Delete(intentPath);
        SyncDirectory(intentPath);
        commitFailed = false;
    }

    private void CommitGeneration(AuthorityHead next)
    {
        if (journal is not null)
        {
            WriteRecord(path + ".advance", Sign(new JournalRecord(slot, last, next), stateKey), false, syncDirectory: true);
            ReconcileJournal(freshlyPrepared: true);
            return;
        }
        if (journalMode)
        {
            WriteRecord(RecordPath(next.Generation), Sign(new JournalRecord(slot, last, next), stateKey),
                false, syncDirectory: true);
            journalRecords++;
        }
        WriteHead(next, true);
        last = next;
    }

    internal byte[]? Exchange(byte[] body, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        byte[] signingKey = secret;
        AuthorityRequest request;
        try { request = Verify<AuthorityRequest>(body, signingKey); }
        catch (InvalidDataException) when (previous is not null)
        {
            signingKey = previous;
            request = Verify<AuthorityRequest>(body, signingKey);
        }
        if (request.Slot != slot || !Digest(request.Nonce))
            throw new InvalidDataException("Invalid slot or challenge.");
        while (!Monitor.TryEnter(sync, 50)) token.ThrowIfCancellationRequested();
        try
        {
            token.ThrowIfCancellationRequested();
            if (commitFailed)
                throw new IOException("An authority commit failed. Restart to reconcile durable state.");
            BindStorageRole(validateOnly: true);
            if (journal is null && RecordExists(path + ".advance"))
                throw new InvalidDataException("Unexpected prepared primary advance.");
            if (ReadHead() != last) throw new IOException("Authority changed outside this service. Restart to reconcile.");
            if (journalMode) RecoverJournal();
            if (journal is not null) ReconcileJournal();
            // Once a new commit begins, complete it even after disconnection.
            token.ThrowIfCancellationRequested();
            if (request.Next is { } digest)
            {
                if (!Digest(digest) || request.Expected != last) return null;
                if (journalMode && journalRecords >= MaxJournalRecords)
                    throw new IOException("Journal capacity exhausted. Preserve history and provision a trusted successor.");
                var next = new AuthorityHead(checked((last?.Generation ?? 0) + 1), digest);
                try { CommitGeneration(next); }
                catch
                {
                    // A write or remote acknowledgement may have succeeded before
                    // the failure. Reconstruct the durable state under the gate.
                    commitFailed = true;
                    throw;
                }
            }
            return Sign(new AuthorityReply(request, last), signingKey);
        }
        finally { Monitor.Exit(sync); }
    }

    internal void Export(string destination)
    {
        lock (sync)
        {
            BindStorageRole(validateOnly: true);
            if (journalMode || HasJournalRecords())
                throw new InvalidDataException("A provisioned authority requires its configured recovery and export procedure.");
            if (commitFailed || RecordExists(path + ".advance") ||
                last is not { } head || ReadHead() != head || !Path.IsPathFullyQualified(destination))
                throw new InvalidDataException("Export requires a reconciled active head and an absolute destination.");
            if (journal is not null && journal.Read() != head)
                throw new InvalidDataException("Export requires the independently confirmed head.");
            WriteRecord(destination, Sign(new Backup(BackupSchema, slot, head), stateKey), false, syncDirectory: true);
            Console.WriteLine($"{head.Generation} {head.Digest}");
        }
    }

    internal void RekeyState(string newKeyFile)
    {
        if (HasJournalRecords() || RecordExists(path + ".advance"))
            throw new InvalidDataException("Reconcile pending primary advances before rekey. Journal records require their dedicated archive key.");
        byte[] newKey = Secret(newKeyFile);
        try
        {
            if (CryptographicOperations.FixedTimeEquals(newKey, stateKey))
                throw new InvalidDataException("The new state key must differ from the current key.");
            if (last is not { } head || ReadHead() != head)
                throw new InvalidDataException("State rekey requires an active head.");
            WriteRecord(path, Sign(head, newKey), true, syncDirectory: true);
        }
        finally { CryptographicOperations.ZeroMemory(newKey); }
    }

    public void Dispose()
    {
        gate.Dispose();
        if (secret is not null) CryptographicOperations.ZeroMemory(secret);
        if (previous is not null) CryptographicOperations.ZeroMemory(previous);
        if (stateKey is not null) CryptographicOperations.ZeroMemory(stateKey);
    }
}
