using System.Collections.Immutable;
using System.Diagnostics;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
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
        public string? StageRoot { get; }
        public bool StageLeaseDisposed { get; }
        public bool StageQuarantined { get; }

        internal CscInputProjectionReaderOnlyException(string outcome, bool readerAccepted,
            Guid invocationId, Guid attemptId, string message, Exception? inner = null,
            string? stageRoot = null, bool stageLeaseDisposed = false, bool stageQuarantined = false)
            : base(message, inner) =>
            (Outcome, ReaderAccepted, InvocationId, AttemptId, StageRoot, StageLeaseDisposed, StageQuarantined) =
            (outcome, readerAccepted, invocationId, attemptId, stageRoot, stageLeaseDisposed, stageQuarantined);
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
        internal CscCaptureHost.CompilerJob.Usage? CompilerJobUsage { get; init; }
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
        string responseRoot, string generatedRoot, string captureDirectory,
        CscInputProjectionBridgeV1? cscInputProjectionBridge = null, string? cscInputProjectionStageRoot = null)
    {
        ArgumentNullException.ThrowIfNull(lease);
        CancellationToken token = lease.Consume(this);
        try
        {
            return Run(lease, token, msbuildArguments, responseRoot, generatedRoot, captureDirectory,
                cscInputProjectionBridge, cscInputProjectionStageRoot);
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
            return Run(lease, token, null, null, null, null, null, null);
        }
        finally
        {
            lease.Release();
        }
    }

    private Completion Run(LaunchLease lease, CancellationToken token, ImmutableArray<string>? msbuildArguments,
        string? responseRoot, string? generatedRoot, string? captureDirectory,
        CscInputProjectionBridgeV1? cscInputProjectionBridge, string? cscInputProjectionStageRoot)
    {
        var (dotnet, compiler, workingDirectory, tempDirectory, runtimeFiles, arguments) = lease.Compiler;
        if ((cscInputProjectionBridge is null) != (cscInputProjectionStageRoot is null) ||
            cscInputProjectionBridge is not null &&
                (msbuildArguments is null || cscInputProjectionBridge.ExpectedContextProvider is null ||
                 cscInputProjectionBridge.Reader is null))
            throw new CscInputProjectionReaderOnlyException("BridgeUnavailable", false,
                lease.RequestScope.InvocationId, lease.RequestScope.AttemptId,
                "Opt-in projection requires a complete prelaunch reader bridge; compiler execution was not run.");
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
                Action<CscCaptureHost.StandardRoslynCapture>? projectionReaderOnly =
                    cscInputProjectionBridge is null ? null : facts =>
                    ReadProjectionOnlyAndStop(lease, token, facts, cscInputProjectionBridge,
                        cscInputProjectionStageRoot!, workingDirectory, dotnet, compiler, runtimeFiles, held);
                var standardResult = CscCaptureHost.RunStandardRoslyn(dotnet.Path, compiler.Path, workingDirectory,
                    tempDirectory, _appContainerSid, forwardedArguments, responseRoot!, generatedRoot!, captureDirectory!,
                    () => lease.CheckLive(token), token, runtimeFiles.SingleOrDefault(pin =>
                        pin.Path == Path.Combine(lease.RequestScope.Root, "observer", "HardwareBridge.CSharpCapture.dll"))?.Path,
                    lease.Compiler.AllowPackedSourceLink, projectionReaderOnly);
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
                    CompilerJobUsage = facts.CompilerJobUsage,
                    DeclaredInputs = facts.DeclaredInputs,
                    ExternalEditorConfigCaptureBytes = editorConfigBytes,
                    ExternalEditorConfigCaptureSha256 = editorConfigSha256
                };
            }
            else
            {
                (exitCode, pid, created, _) = CscCaptureHost.RunStandardRoslyn(dotnet.Path, compiler.Path, workingDirectory,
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

    private static void ReadProjectionOnlyAndStop(LaunchLease lease, CancellationToken token,
        CscCaptureHost.StandardRoslynCapture capture, CscInputProjectionBridgeV1 bridge,
        string stageRoot, string workingDirectory, ImagePin dotnet, ImagePin compiler,
        ImmutableArray<ImagePin> runtimePins, List<(FileStream Stream, RuntimeImage Image)> held)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        Scope scope = lease.RequestScope;
        string fullStageRoot = Path.GetFullPath(stageRoot);
        string? stageParent = Path.GetDirectoryName(fullStageRoot);
        string fullAttemptRoot = Path.GetFullPath(scope.Root);
        if (scope.DeadlineUtc is not { } deadlineUtc || deadlineUtc <= DateTimeOffset.UtcNow ||
            !Path.IsPathFullyQualified(stageRoot) ||
            !SameOrBelow(fullAttemptRoot, fullStageRoot) || stageParent is null ||
            !SameOrBelow(fullAttemptRoot, stageParent) ||
            StringComparer.OrdinalIgnoreCase.Equals(fullAttemptRoot, stageParent) ||
            !Directory.Exists(stageParent) || Directory.Exists(fullStageRoot) || File.Exists(fullStageRoot) ||
            !StringComparer.OrdinalIgnoreCase.Equals(Path.GetFullPath(workingDirectory),
                Path.GetFullPath(lease.Compiler.WorkingDirectory)))
            throw new CscInputProjectionReaderOnlyException("HostContextUnavailable", false,
                scope.InvocationId, scope.AttemptId,
                "Host projection context is expired, outside the attempt, or the reserved fresh root already exists; compiler execution was not run.");

        using var stageParentLease = GeneratedOutputCapture.PinDirectoryIdentity(stageParent);
        lease.CheckLive(token);
        var toolPins = runtimePins.Select(pin =>
        {
            RuntimeImage image = held.Single(item =>
                StringComparer.OrdinalIgnoreCase.Equals(item.Image.Path, pin.Path)).Image;
            return new CscInputProjectionToolPinV1(image.Path, image.Bytes, image.Sha256);
        }).ToImmutableArray();
        RuntimeImage pinnedDotnet = held.Single(item =>
            StringComparer.OrdinalIgnoreCase.Equals(item.Image.Path, dotnet.Path)).Image;
        RuntimeImage pinnedCompiler = held.Single(item =>
            StringComparer.OrdinalIgnoreCase.Equals(item.Image.Path, compiler.Path)).Image;
        var request = new CscInputProjectionRequestV1("csc-input-projection/v1",
            scope.InvocationId, scope.AttemptId, scope.RequestSha256, deadlineUtc, workingDirectory,
            capture.ResponseBytes, capture.ResponseSha256, capture.ExternalEditorConfigCaptureBytes,
            capture.ExternalEditorConfigCaptureSha256,
            capture.DeclaredInputs.Select((row, ordinal) => new CscInputProjectionInputV1(
                ordinal, row.ArgumentIndex, row.Kind, row.Path, row.Bytes.Length, row.Sha256, row.Bytes))
                .ToImmutableArray(),
            new CscInputProjectionToolPinV1(pinnedDotnet.Path, pinnedDotnet.Bytes, pinnedDotnet.Sha256),
            new CscInputProjectionToolPinV1(pinnedCompiler.Path, pinnedCompiler.Bytes, pinnedCompiler.Sha256),
            toolPins);
        var providerContext = new CscInputProjectionProviderContextV1(scope.InvocationId, scope.AttemptId,
            scope.RequestSha256, deadlineUtc, workingDirectory, fullStageRoot);

        Exception? readerFailure = null;
        bool readerAccepted = false;
        bool stageLeaseDisposed = false;
        try
        {
            CscInputProjectionExpectedContextV1 expected = bridge.ExpectedContextProvider(providerContext, token) ??
                throw new InvalidDataException("Independent projection ExpectedContext is unavailable.");
            if (expected.InvocationId != scope.InvocationId || expected.AttemptId != scope.AttemptId ||
                expected.RequestSha256 != scope.RequestSha256 || expected.DeadlineUtc != deadlineUtc ||
                !StringComparer.OrdinalIgnoreCase.Equals(expected.WorkingDirectory, workingDirectory) ||
                !StringComparer.OrdinalIgnoreCase.Equals(expected.EditorConfigCapture?.ScopePlan?.StagingRoot, fullStageRoot) ||
                expected.ResponseSha256 != capture.ResponseSha256 ||
                expected.SidecarSha256 != capture.ExternalEditorConfigCaptureSha256)
                throw new InvalidDataException("Independent ExpectedContext differs from the original Host attempt pins.");

            lease.CheckLive(token);
            if (DateTimeOffset.UtcNow >= deadlineUtc)
                throw new OperationCanceledException("Host projection deadline expired before reader invocation.", token);
            if (Directory.Exists(fullStageRoot) || File.Exists(fullStageRoot))
                throw new InvalidDataException("Projection provider created the reserved stage root before the Studio reader.");
            CscInputProjectionResultV1 result = bridge.Reader(request, expected, token) ??
                throw new InvalidDataException("Projection reader returned no stage result.");
            IDisposable stageLease = result.StageLease ??
                throw new InvalidDataException("Projection reader returned no stage lease.");
            try
            {
                ValidateProjectionResult(result, capture.DeclaredInputs, capture.ResponseBytes,
                    workingDirectory, lease.Compiler.AllowPackedSourceLink, dotnet.Path, compiler.Path,
                    fullStageRoot, token);
                lease.CheckLive(token);
                if (DateTimeOffset.UtcNow >= deadlineUtc)
                    throw new OperationCanceledException("Host projection deadline expired during reader invocation.", token);
            }
            finally
            {
                stageLease.Dispose();
                stageLeaseDisposed = true;
            }
            readerAccepted = true;
        }
        catch (Exception ex)
        {
            readerFailure = ex;
        }

        bool hasStageRoot;
        bool protectedStageRoot = InspectProjectionStageQuarantine(fullAttemptRoot, stageParent,
            fullStageRoot, out hasStageRoot);
        string? retainedStageRoot = hasStageRoot ? fullStageRoot : null;
        bool cancelled = readerFailure is OperationCanceledException;
        if (readerFailure is not null)
        {
            string outcome = hasStageRoot
                ? protectedStageRoot ? cancelled ? "ReaderCancelledStageQuarantined" : "ReaderRefusedStageQuarantined"
                    : cancelled ? "ReaderCancelledArtifactsUnverified" : "ReaderRefusedArtifactsUnverified"
                : cancelled ? "ReaderCancelled" : "ReaderRefused";
            throw new CscInputProjectionReaderOnlyException(outcome, false,
                scope.InvocationId, scope.AttemptId,
                "Projection reader did not complete; compiler execution was not run. Any retained stage remains inside this unique Host attempt.",
                readerFailure, retainedStageRoot, stageLeaseDisposed, protectedStageRoot);
        }

        string acceptedOutcome = protectedStageRoot
            ? "ReaderAcceptedCompilerNotRunStageQuarantined"
            : "ReaderAcceptedCompilerNotRunArtifactsUnverified";
        throw new CscInputProjectionReaderOnlyException(acceptedOutcome, readerAccepted,
            scope.InvocationId, scope.AttemptId,
            "Projection reader accepted the Host-pinned inputs; compiler execution was not run. The fresh stage remains inside this unique Host attempt.",
            stageRoot: retainedStageRoot, stageLeaseDisposed: stageLeaseDisposed,
            stageQuarantined: protectedStageRoot);
    }

    private static bool InspectProjectionStageQuarantine(string attemptRoot, string stageParent,
        string stageRoot, out bool exists)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        exists = false;
        try
        {
            string fullParent = Path.GetFullPath(stageParent);
            string fullRoot = Path.GetFullPath(stageRoot);
            string fullAttemptRoot = Path.GetFullPath(attemptRoot);
            if (!SameOrBelow(fullAttemptRoot, fullParent) ||
                StringComparer.OrdinalIgnoreCase.Equals(fullAttemptRoot, fullParent) ||
                !StringComparer.OrdinalIgnoreCase.Equals(Path.GetDirectoryName(fullRoot), fullParent))
                return false;
            FileAttributes attributes;
            try { attributes = File.GetAttributes(fullRoot); }
            catch (FileNotFoundException) { return false; }
            catch (DirectoryNotFoundException) { return false; }
            exists = true;
            if ((attributes & FileAttributes.Directory) == 0 ||
                (attributes & FileAttributes.ReparsePoint) != 0)
                return false;

            using var rootLease = GeneratedOutputCapture.PinDirectoryIdentity(fullRoot);
            DirectorySecurity security = new DirectoryInfo(fullRoot)
                .GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access);
            SecurityIdentifier? currentUser = WindowsIdentity.GetCurrent().User;
            if (currentUser is null) return false;
            if (security.GetOwner(typeof(SecurityIdentifier)) is not SecurityIdentifier owner)
                return false;
            if (!owner.Equals(currentUser) || !security.AreAccessRulesProtected)
                return false;

            SecurityIdentifier system = new(WellKnownSidType.LocalSystemSid, null);
            var rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier))
                .Cast<FileSystemAccessRule>().ToArray();
            if (rules.Length != 2) return false;
            bool sawUser = false;
            bool sawSystem = false;
            foreach (FileSystemAccessRule rule in rules)
            {
                if (rule.AccessControlType != AccessControlType.Allow || rule.IsInherited ||
                    rule.InheritanceFlags != (InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit) ||
                    rule.PropagationFlags != PropagationFlags.None ||
                    rule.FileSystemRights != (FileSystemRights.FullControl | FileSystemRights.Synchronize) ||
                    rule.IdentityReference is not SecurityIdentifier sid)
                    return false;
                if (sid.Equals(currentUser) && !sawUser) sawUser = true;
                else if (sid.Equals(system) && !sawSystem) sawSystem = true;
                else return false;
            }
            return sawUser && sawSystem;
        }
        catch
        {
            exists = true;
            return false;
        }
    }

    private static void ValidateProjectionResult(CscInputProjectionResultV1 result,
        ImmutableArray<DeclaredInput> inputs, ImmutableArray<byte> responseBytes,
        string workingDirectory, bool allowPackedSourceLink, string dotnetPath, string compilerPath,
        string stageRoot, CancellationToken token)
    {
        if (result.Arguments.IsDefault || result.Arguments.Length is < 1 or > 8192 ||
            result.Arguments.Any(argument => argument is null || argument.Length > 32767 ||
                argument != argument.Trim() || argument.Any(char.IsControl)) || result.Joins.IsDefault ||
            result.Joins.Length != inputs.Length || responseBytes.IsDefaultOrEmpty)
            throw new InvalidDataException("Projection reader returned malformed bounded arguments or ordered joins.");

        string[] originalArguments = TargetInputCapture.ResponseArguments(responseBytes.ToArray());
        if (originalArguments.Length != result.Arguments.Length || originalArguments.Length > 8192)
            throw new InvalidDataException("Projected argv count differs from the original response-expanded argv.");
        bool sourceLink = allowPackedSourceLink && originalArguments.Any(argument => argument.Length > 1 &&
            argument[0] is '/' or '-' && argument.AsSpan(1).StartsWith("sourcelink:", StringComparison.OrdinalIgnoreCase));
        string? sourceLinkResponse = sourceLink ? Encoding.UTF8.GetString(responseBytes.AsSpan()) : null;
        var parsedInputs = CscCaptureHost.CompilerInputPathsWithIndices(workingDirectory, originalArguments,
            token, allowAbsolute: true, sourceLinkResponse: sourceLinkResponse).ToArray();
        if (parsedInputs.Length != inputs.Length)
            throw new InvalidDataException("Indexed Csc input rows differ from the pinned response parser.");

        string fullStageRoot = Path.GetFullPath(stageRoot);
        if (!Directory.Exists(fullStageRoot) || File.Exists(fullStageRoot))
            throw new InvalidDataException("Projection reader did not create its reserved fresh stage root.");
        var joinByArgumentIndex = new Dictionary<int, CscInputProjectionJoinV1>();
        for (int i = 0; i < inputs.Length; i++)
        {
            DeclaredInput input = inputs[i];
            CscInputProjectionJoinV1 join = result.Joins[i];
            var parsed = parsedInputs[i];
            string originalPath = Path.GetFullPath(parsed.RelativePath, workingDirectory);
            if (string.IsNullOrWhiteSpace(join.StagedPath) || !Path.IsPathFullyQualified(join.StagedPath))
                throw new InvalidDataException("Projection reader returned a non-absolute staged path.");
            string stagedPath = Path.GetFullPath(join.StagedPath);
            if (parsed.ArgumentIndex != input.ArgumentIndex || parsed.Kind != input.Kind ||
                !StringComparer.OrdinalIgnoreCase.Equals(originalPath, input.Path) ||
                join.Ordinal != i ||
                join.ArgumentIndex != input.ArgumentIndex || join.Kind != input.Kind ||
                !StringComparer.Ordinal.Equals(join.OriginalPath, input.Path) ||
                join.OriginalSha256 != input.Sha256 || join.StagedLength != input.Bytes.Length ||
                join.StagedSha256 != input.Sha256 || !Path.IsPathFullyQualified(join.StagedPath) ||
                !StringComparer.Ordinal.Equals(join.StagedPath, stagedPath) ||
                !SameOrBelow(fullStageRoot, stagedPath) || !joinByArgumentIndex.TryAdd(join.ArgumentIndex, join))
                throw new InvalidDataException("Projection reader returned a join outside the original ordered input pins.");

            using FileStream staged = GeneratedOutputCapture.OpenPinnedRead(stagedPath);
            if (staged.Length != input.Bytes.Length || Hash(staged, input.Bytes.Length, token) != input.Sha256)
                throw new InvalidDataException("Projection stage bytes differ from the original Host-pinned input.");
        }

        if (sourceLink && result.Joins.Any(join => join.Kind == "embeddedFile"))
        {
            // /embed can precede its source. Resolve membership after validating all
            // indexed joins, without treating two byte-identical paths as one source.
            var sources = new Dictionary<string, CscInputProjectionJoinV1>(StringComparer.OrdinalIgnoreCase);
            foreach (var source in result.Joins)
                if (source.Kind == "source" && !sources.TryAdd(source.OriginalPath, source))
                    throw new InvalidDataException("Ambiguous projected source for embedded input.");
            foreach (var embedded in result.Joins)
            {
                if (embedded.Kind != "embeddedFile") continue;
                token.ThrowIfCancellationRequested();
                if (!sources.TryGetValue(embedded.OriginalPath, out var source) ||
                    !StringComparer.Ordinal.Equals(source.StagedPath, embedded.StagedPath) ||
                    source.StagedLength != embedded.StagedLength || source.StagedSha256 != embedded.StagedSha256)
                    throw new InvalidDataException("Embedded input must reuse the exact projected source.");
            }
        }

        for (int index = 0; index < originalArguments.Length; index++)
        {
            string expectedArgument = originalArguments[index];
            if (joinByArgumentIndex.TryGetValue(index, out CscInputProjectionJoinV1? join))
            {
                if (join.Kind == "source") expectedArgument = join.StagedPath;
                else
                {
                    int colon = expectedArgument.IndexOf(':');
                    if (colon < 1 || colon == expectedArgument.Length - 1)
                        throw new InvalidDataException("File-bearing option token is ambiguous at its declared response index.");
                    string stagedOperand = join.Kind == "embeddedFile" && join.StagedPath.IndexOfAny([',', ';']) >= 0
                        ? "\"" + join.StagedPath + "\"" : join.StagedPath;
                    expectedArgument = expectedArgument[..(colon + 1)] + stagedOperand;
                }
            }
            if (!StringComparer.Ordinal.Equals(result.Arguments[index], expectedArgument))
                throw new InvalidDataException("Projected argv changed a non-input token or did not use its exact staged input path.");
        }

        long commandLineLength = 2L + dotnetPath.Length + 1;
        foreach (string argument in new[] { "exec", compilerPath, "/noconfig" }.Concat(result.Arguments))
            commandLineLength += 1 + QuotedCommandArgumentLength(argument);
        // CreateProcess's 32767-character limit includes the terminating NUL.
        if (commandLineLength > 32766)
            throw new InvalidDataException("Projected Csc command line exceeds the existing Windows bound.");
    }

    private static long QuotedCommandArgumentLength(string argument)
    {
        if (argument.Length != 0 && !argument.Any(character => char.IsWhiteSpace(character) || character == '"'))
            return argument.Length;
        long length = 2;
        int slashes = 0;
        foreach (char character in argument)
        {
            if (character == '\\') { slashes++; continue; }
            length += character == '"' ? 2L * slashes + 2 : slashes + 1L;
            slashes = 0;
        }
        return length + 2L * slashes;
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
