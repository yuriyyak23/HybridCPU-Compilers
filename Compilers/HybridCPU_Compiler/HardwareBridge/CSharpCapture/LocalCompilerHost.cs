using System.Collections.Immutable;
using System.Diagnostics;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using HardwareBridge.CscLaunchProbe;

namespace HybridCPU.Compiler.HardwareBridge.CSharpCapture;

/// <summary>In-process Windows launch authority held by the trusted compiler host.</summary>
public sealed class LocalCompilerHost
{
    /// <summary>Host-owned attempt metadata supplied to an independent expected-context provider.</summary>
    public sealed record CscInputProjectionProviderContextV1(Guid InvocationId, Guid AttemptId,
        string RequestSha256, DateTimeOffset DeadlineUtc, string WorkingDirectory, string StagingRoot);

    public sealed record CscInputProjectionInputV1(int Ordinal, int ArgumentIndex, string Kind,
        string OriginalPath, long ByteLength, string Sha256, ImmutableArray<byte> RawBytes);

    public sealed record CscInputProjectionToolPinV1(string Path, long ByteLength, string Sha256);

    /// <summary>Logical in-process csc-input-projection/v1 request. No JSON wire is implied.</summary>
    public sealed record CscInputProjectionRequestV1(string Schema, Guid InvocationId, Guid AttemptId,
        string RequestSha256, DateTimeOffset DeadlineUtc, string WorkingDirectory,
        ImmutableArray<byte> ResponseBytes, string ResponseSha256,
        ImmutableArray<byte> SidecarBytes, string? SidecarSha256,
        ImmutableArray<CscInputProjectionInputV1> Inputs,
        CscInputProjectionToolPinV1 Dotnet, CscInputProjectionToolPinV1 Compiler,
        ImmutableArray<CscInputProjectionToolPinV1> RuntimeFiles);

    public sealed record CscInputProjectionInputExpectedV1(int Ordinal, int ArgumentIndex, string Kind,
        string OriginalPath, long ByteLength, string Sha256);

    public sealed record CscInputProjectionEditorConfigRowExpectedV1(int InputOrdinal, string Path,
        string ScopeDirectory, string WorkingDirectoryRelativeToScope, long ByteLength, string Sha256);

    public sealed record CscInputProjectionScopeSourcePinV1(int InputOrdinal, string Path,
        long ByteLength, string Sha256);

    public sealed record CscInputProjectionScopeAnalyzerConfigPinV1(int InputOrdinal, string Path,
        long ByteLength, string Sha256, ImmutableArray<byte> Bytes);

    public sealed record CscInputProjectionScopePlanExpectedV1(string StagingRoot,
        ImmutableArray<CscInputProjectionScopeSourcePinV1> OrderedSources,
        ImmutableArray<CscInputProjectionScopeAnalyzerConfigPinV1> OrderedAnalyzerConfigs);

    public sealed record CscInputProjectionEditorConfigCaptureExpectedV1(string WorkingDirectory,
        string ResponseSha256, ImmutableArray<CscInputProjectionEditorConfigRowExpectedV1> OrderedConfigs,
        CscInputProjectionScopePlanExpectedV1 ScopePlan);

    /// <summary>Independent caller-owned pins; this value is never built from a request.</summary>
    public sealed record CscInputProjectionExpectedContextV1(Guid InvocationId, Guid AttemptId,
        string RequestSha256, DateTimeOffset DeadlineUtc, string WorkingDirectory,
        string ResponseSha256, string? SidecarSha256,
        ImmutableArray<CscInputProjectionInputExpectedV1> OrderedInputs,
        CscInputProjectionToolPinV1 Dotnet, CscInputProjectionToolPinV1 Compiler,
        ImmutableArray<CscInputProjectionToolPinV1> RuntimeFiles,
        CscInputProjectionEditorConfigCaptureExpectedV1 EditorConfigCapture);

    public sealed record CscInputProjectionJoinV1(int Ordinal, int ArgumentIndex, string Kind,
        string OriginalPath, string OriginalSha256, string StagedPath, long StagedLength, string StagedSha256);

    /// <summary>Reader output owns its stage lease. Host disposes it before returning reader-only.</summary>
    public sealed record CscInputProjectionResultV1(ImmutableArray<string> Arguments,
        ImmutableArray<CscInputProjectionJoinV1> Joins, IDisposable StageLease);

    public delegate CscInputProjectionExpectedContextV1 CscInputProjectionExpectedContextProviderV1(
        CscInputProjectionProviderContextV1 context, CancellationToken token);
    public delegate CscInputProjectionResultV1 CscInputProjectionReaderV1(
        CscInputProjectionRequestV1 request, CscInputProjectionExpectedContextV1 expected, CancellationToken token);

    public sealed record CscInputProjectionBridgeV1(
        CscInputProjectionExpectedContextProviderV1 ExpectedContextProvider,
        CscInputProjectionReaderV1 Reader);

    /// <summary>Reader acceptance is recorded while compiler execution remains NotRun.</summary>
    public sealed class CscInputProjectionReaderOnlyException : InvalidOperationException
    {
        public string Outcome { get; }
        public bool ReaderAccepted { get; }
        public Guid InvocationId { get; }
        public Guid AttemptId { get; }

        internal CscInputProjectionReaderOnlyException(string outcome, bool readerAccepted,
            Guid invocationId, Guid attemptId, string message, Exception? inner = null)
            : base(message, inner) =>
            (Outcome, ReaderAccepted, InvocationId, AttemptId) =
            (outcome, readerAccepted, invocationId, attemptId);
    }

    public sealed record Scope(Guid InvocationId, Guid AttemptId, string RequestSha256,
        string Root, long Generation, TimeSpan Timeout)
    {
        /// <summary>The absolute deadline assigned once at the beginning of the enclosing Host attempt.</summary>
        internal DateTimeOffset? DeadlineUtc { get; init; }
        /// <summary>Monotonic timestamp captured at the same Host attempt boundary as <see cref="DeadlineUtc"/>.</summary>
        internal long? DeadlineStartTimestamp { get; init; }
    }

    public sealed record ImagePin(string Path, string Sha256);

    public sealed record Selection(ImagePin Dotnet, ImagePin Compiler, string WorkingDirectory,
        string TempDirectory, ImmutableArray<ImagePin> RuntimeFiles, ImmutableArray<string> Arguments)
    {
        internal bool AllowPackedSourceLink { get; init; }
    }

    public sealed record RuntimeImage(string Path, long Bytes, string Sha256, Guid? Mvid, Version? AssemblyVersion);

    public sealed record DeclaredInput(string Kind, string Path, string Sha256, ImmutableArray<byte> Bytes)
    {
        public int ArgumentIndex { get; init; }
    }

    public sealed record CaptureObservation(ImmutableArray<byte> ResponseBytes, string ResponseSha256,
        string? GeneratedOutputReceiptSha256,
        string? GeneratedCaptureDirectory = null,
        ImmutableArray<(string Path, long Bytes, string Sha256)> GeneratedFiles = default)
    {
        internal ImagePin? Trace { get; init; }
        public ImmutableArray<DeclaredInput> DeclaredInputs { get; internal init; }
        public ImmutableArray<byte> ExternalEditorConfigCaptureBytes { get; init; } = [];
        public string? ExternalEditorConfigCaptureSha256 { get; init; }
    }

    public sealed record Completion(Scope RequestScope, int ExitCode, int ProcessId, long CreationFileTimeUtc,
        ImmutableArray<RuntimeImage> Images)
    {
        public CaptureObservation? Capture { get; internal init; }
    }

    private readonly string _appContainerSid;
    internal string AppContainerSid => _appContainerSid;

    /// <summary>The host supplies the provisioned sandbox identity from its own configuration.</summary>
    public LocalCompilerHost(string appContainerSid)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Local compiler launch requires Windows AppContainer and Job containment.");
        if (!WindowsAppContainerV1.IsProfileSid(appContainerSid))
            throw new ArgumentException("Expected a host-provisioned AppContainer SID.", nameof(appContainerSid));
        _appContainerSid = appContainerSid;
    }

    /// <summary>Authorize a single launch. Disposal revokes a pending or running launch.</summary>
    public LaunchLease Issue(Scope scope, Selection selection, CancellationToken lifetime = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(selection);
        ArgumentNullException.ThrowIfNull(selection.Dotnet);
        ArgumentNullException.ThrowIfNull(selection.Compiler);
        lifetime.ThrowIfCancellationRequested();
        if (scope.InvocationId == Guid.Empty || scope.AttemptId == Guid.Empty ||
            !IsDigest(scope.RequestSha256) || scope.Generation < 0 ||
            scope.Timeout < TimeSpan.FromMilliseconds(1) || scope.Timeout > TimeSpan.FromMinutes(10))
            throw new ArgumentException("Invalid local compiler scope.", nameof(scope));
        ValidatePath(scope.Root);
        return new LaunchLease(this, scope, selection, lifetime);
    }

    internal Completion RunStandardRoslyn(LaunchLease lease, ImmutableArray<string> msbuildArguments,
        string responseRoot, string generatedRoot, string captureDirectory)
    {
        ArgumentNullException.ThrowIfNull(lease);
        CancellationToken token = lease.Consume(this);
        try
        {
            return Run(lease, token, msbuildArguments, responseRoot, generatedRoot, captureDirectory);
        }
        finally
        {
            lease.Release();
        }
    }
    /// <summary>Launch the selected SDK's compiler with an explicit bounded set of runtime pins.</summary>
    public Completion RunStandardRoslyn(LaunchLease lease)
    {
        ArgumentNullException.ThrowIfNull(lease);
        CancellationToken token = lease.Consume(this);
        try
        {
            return Run(lease, token, null, null, null, null);
        }
        finally
        {
            lease.Release();
        }
    }

    private Completion Run(LaunchLease lease, CancellationToken token, ImmutableArray<string>? msbuildArguments,
        string? responseRoot, string? generatedRoot, string? captureDirectory)
    {
        var (dotnet, compiler, workingDirectory, tempDirectory, runtimeFiles, arguments) = lease.Compiler;
        lease.CheckLive(token);
        ValidatePath(workingDirectory);
        ValidatePath(tempDirectory);
        ValidatePath(dotnet.Path);
        ValidatePath(compiler.Path);
        string installation = Path.GetDirectoryName(dotnet.Path)!;
        string[] compilerPath = Path.GetRelativePath(installation, compiler.Path).Split(Path.DirectorySeparatorChar);
        if (!Path.GetFileName(dotnet.Path).Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase) ||
            compilerPath is not [var sdk, var version, var roslyn, var bin, var csc] ||
            !sdk.Equals("sdk", StringComparison.OrdinalIgnoreCase) || version is "." or ".." ||
            !roslyn.Equals("Roslyn", StringComparison.OrdinalIgnoreCase) ||
            !bin.Equals("bincore", StringComparison.OrdinalIgnoreCase) ||
            !csc.Equals("csc.dll", StringComparison.OrdinalIgnoreCase) ||
            !SameOrBelow(lease.RequestScope.Root, workingDirectory) ||
            !SameOrBelow(lease.RequestScope.Root, tempDirectory) ||
            tempDirectory.Equals(lease.RequestScope.Root, StringComparison.OrdinalIgnoreCase) ||
            arguments.IsDefault || runtimeFiles.IsDefault || runtimeFiles.Length > 4096)
            throw new InvalidDataException("Local compiler selection or launch scope is invalid.");

        Stack<IDisposable> handles = new();
        HashSet<string> directories = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> images = new(StringComparer.OrdinalIgnoreCase);
        List<(FileStream Stream, RuntimeImage Image)> held = new();
        long bytes = 0;
        try
        {
            HoldDirectory(lease.RequestScope.Root);
            HoldDirectory(workingDirectory);
            HoldDirectory(tempDirectory);
            GeneratedOutputCapture.ValidateFreshRoot(tempDirectory);
            HoldImage(dotnet);
            HoldImage(compiler);
            foreach (ImagePin pin in runtimeFiles)
                HoldImage(pin);
            string compilerDirectory = Path.GetDirectoryName(compiler.Path)!;
            if (!new[] { "csc.deps.json", "csc.runtimeconfig.json", "Microsoft.CodeAnalysis.dll",
                    "Microsoft.CodeAnalysis.CSharp.dll" }.All(name => images.Contains(Path.Combine(compilerDirectory, name))))
                throw new InvalidDataException("Local SDK compiler support files require host pins.");

            lease.CheckLive(token);
            int exitCode;
            int pid;
            long created;
            CaptureObservation? capture = null;
            if (msbuildArguments is { } forwardedArguments)
            {
                var standardResult = CscCaptureHost.RunStandardRoslyn(dotnet.Path, compiler.Path, workingDirectory,
                    tempDirectory, _appContainerSid, forwardedArguments, responseRoot!, generatedRoot!, captureDirectory!,
                    () => lease.CheckLive(token), token, runtimeFiles.SingleOrDefault(pin =>
                        pin.Path == Path.Combine(lease.RequestScope.Root, "observer", "HardwareBridge.CSharpCapture.dll"))?.Path,
                    lease.Compiler.AllowPackedSourceLink);
                exitCode = standardResult.ExitCode;
                pid = standardResult.ProcessId;
                created = standardResult.CreationFileTimeUtc;
                var facts = standardResult.Capture;
                ImmutableArray<byte> editorConfigBytes = facts.ExternalEditorConfigCaptureBytes;
                string? editorConfigSha256 = facts.ExternalEditorConfigCaptureSha256;
                if (editorConfigBytes.IsDefaultOrEmpty)
                {
                    if (editorConfigSha256 is not null)
                        throw new InvalidDataException("External EditorConfig sidecar pin has no raw bytes.");
                    editorConfigBytes = [];
                }
                else if (editorConfigSha256 is null || !IsDigest(editorConfigSha256) ||
                         Convert.ToHexStringLower(SHA256.HashData(editorConfigBytes.AsSpan())) != editorConfigSha256)
                    throw new InvalidDataException("External EditorConfig sidecar bytes differ from their raw SHA-256 pin.");
                capture = new CaptureObservation(facts.ResponseBytes, facts.ResponseSha256,
                    facts.GeneratedOutputReceiptSha256, facts.CaptureDirectory, facts.Files)
                {
                    Trace = facts.Trace,
                    DeclaredInputs = facts.DeclaredInputs,
                    ExternalEditorConfigCaptureBytes = editorConfigBytes,
                    ExternalEditorConfigCaptureSha256 = editorConfigSha256
                };
            }
            else
            {
                (exitCode, pid, created) = CscCaptureHost.RunStandardRoslyn(dotnet.Path, compiler.Path, workingDirectory,
                    tempDirectory, _appContainerSid, arguments, () => lease.CheckLive(token), token);
            }
            foreach (var (stream, image) in held)
            {
                lease.CheckLive(token);
                if (Hash(stream, image.Bytes, token) != image.Sha256)
                    throw new InvalidDataException("Selected runtime changed during compiler execution.");
            }
            return lease.Complete(new Completion(lease.RequestScope, exitCode, pid, created,
                held.Select(entry => entry.Image).ToImmutableArray()) { Capture = capture }, token);
        }
        finally
        {
            while (handles.TryPop(out IDisposable? handle))
                handle.Dispose();
        }

        void HoldDirectory(string path)
        {
            ValidatePath(path);
            Stack<string> chain = new();
            for (DirectoryInfo? item = new DirectoryInfo(path); item?.Parent is not null; item = item.Parent)
            {
                if (chain.Count == 128) throw new InvalidDataException("Local compiler path is too deep.");
                chain.Push(item.FullName);
            }
            while (chain.TryPop(out string? directory))
            {
                token.ThrowIfCancellationRequested();
                if (directories.Add(directory)) handles.Push(GeneratedOutputCapture.PinDirectoryIdentity(directory));
            }
        }

        void HoldImage(ImagePin pin)
        {
            lease.CheckLive(token);
            if (pin is null || !IsDigest(pin.Sha256))
                throw new InvalidDataException("Expected a pinned runtime file.");
            ValidatePath(pin.Path);
            if (!images.Add(pin.Path))
                throw new InvalidDataException("Duplicate local runtime file.");
            HoldDirectory(Path.GetDirectoryName(pin.Path)!);
            FileStream stream = GeneratedOutputCapture.OpenPinnedRead(pin.Path);
            handles.Push(stream);
            long length = stream.Length;
            if (length is < 1 or > 512L * 1024 * 1024 || (bytes += length) > 8L * 1024 * 1024 * 1024)
                throw new InvalidDataException("Local runtime inventory exceeds its byte budget.");
            string sha = Hash(stream, length, token);
            if (sha != pin.Sha256)
                throw new InvalidDataException("Selected runtime differs from its host pin.");
            Guid? mvid = null;
            Version? assemblyVersion = null;
            if (pin.Path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            {
                stream.Position = 0;
                using var pe = new PEReader(stream, PEStreamOptions.LeaveOpen);
                if (pe.HasMetadata)
                {
                    var metadata = pe.GetMetadataReader();
                    mvid = metadata.GetGuid(metadata.GetModuleDefinition().Mvid);
                    if (metadata.IsAssembly) assemblyVersion = metadata.GetAssemblyDefinition().Version;
                }
            }
            if (pin == compiler && (mvid is null || assemblyVersion is null))
                throw new InvalidDataException("Expected a managed SDK csc.dll.");
            held.Add((stream, new RuntimeImage(pin.Path, length, sha, mvid, assemblyVersion)));
        }
    }

    private static string Hash(FileStream stream, long length, CancellationToken token)
    {
        if (stream.Length != length)
            throw new InvalidDataException("Local runtime file changed length.");
        stream.Position = 0;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[65536];
        long remaining = length;
        while (remaining > 0)
        {
            token.ThrowIfCancellationRequested();
            int count = (int)Math.Min(remaining, buffer.Length);
            stream.ReadExactly(buffer.AsSpan(0, count));
            hash.AppendData(buffer, 0, count);
            remaining -= count;
        }
        if (stream.ReadByte() != -1)
            throw new InvalidDataException("Local runtime file grew during read.");
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private static bool IsDigest(string? sha) => sha is { Length: 64 } && sha.All(char.IsAsciiHexDigitLower);

    private static bool SameOrBelow(string root, string path) =>
        path.Equals(root, StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith(Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase);

    private static void ValidatePath(string path)
    {
        if (path is not { Length: >= 4 and <= 32767 } || !Path.IsPathFullyQualified(path) ||
            !char.IsAsciiLetter(path[0]) || path[1] != ':' || path.AsSpan(2).Contains(':') ||
            path != Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)) ||
            new DriveInfo(Path.GetPathRoot(path)!).DriveType != DriveType.Fixed)
            throw new InvalidDataException("Expected a canonical path on a fixed local drive.");
    }

    public sealed class LaunchLease : IDisposable
    {
        private readonly LocalCompilerHost _owner;
        private readonly CancellationTokenSource _stop;
        private readonly long _issuedAt = Stopwatch.GetTimestamp();
        private readonly object _gate = new();
        private bool _spent;
        private bool _running;
        private bool _revoked;
        internal Scope RequestScope { get; }
        internal Selection Compiler { get; }

        internal LaunchLease(LocalCompilerHost owner, Scope scope, Selection selection, CancellationToken lifetime)
        {
            _owner = owner;
            RequestScope = scope;
            Compiler = selection;
            _stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
            _stop.CancelAfter(scope.Timeout);
        }

        internal CancellationToken Consume(LocalCompilerHost owner)
        {
            lock (_gate)
            {
                if (!ReferenceEquals(owner, _owner) || _spent || _revoked)
                    throw new InvalidOperationException("Local compiler lease is unavailable.");
                CancellationToken token = _stop.Token;
                CheckLive(token);
                _spent = _running = true;
                return token;
            }
        }

        internal void CheckLive(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (Stopwatch.GetElapsedTime(_issuedAt) >= RequestScope.Timeout)
                throw new OperationCanceledException("Local compiler lease expired.", token);
        }

        internal void Release()
        {
            lock (_gate)
            {
                _running = false;
                _stop.Dispose();
            }
        }

        internal Completion Complete(Completion value, CancellationToken token)
        {
            lock (_gate)
            {
                CheckLive(token);
                return value;
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_revoked) return;
                _revoked = true;
                if (_running) _stop.Cancel();
                else _stop.Dispose();
            }
        }
    }
}
