using System;
using System.Collections.Generic;
using System.Linq;
using HybridCPU.Compiler.Core.IR.Authority;
using HybridCPU.Compiler.Core.IR.Bridge;
using HybridCPU.Compiler.Core.IR.Contours;
using HybridCPU.Compiler.Core.IR.Intent;
using HybridCPU.Compiler.Core.IR.Lowering;
using CompilerTypedSlotFactStaging = HybridCPU.Compiler.Core.IR.Bridge.TypedSlotFactStaging;

namespace HybridCPU.Compiler.Core.IR.Artifacts;

public enum CompilerArtifactKind
{
    VliwCarrierImage = 0,
    IrBundleAnnotations,
    DescriptorAbiPayload,
    TypedSlotFacts,
    IrAdmissibilityAgreement,
    RuntimeBridgeEnvelope,
    CompilerEvidenceEnvelope,
    TelemetrySnapshot
}

public enum SidebandRequirement
{
    Forbidden = 0,
    OptionalCompatibility,
    RequiredForTransport,
    RequiredForDescriptorSubmit,
    RequiredForBridgeValidation
}

public enum SidebandPreservationClass
{
    None = 0,
    EmptyCompatibility,
    PreservedCompilerSideband
}

public enum DescriptorAbiStatus
{
    None = 0,
    ValidTransportDescriptor,
    ParserOnlyDescriptor,
    HelperOnlyDescriptor,
    RejectedDescriptor,
    FutureGatedDescriptor
}

public sealed record CompilerPackageIdentity(
    Guid PackageId,
    int CompilerContractVersion,
    SemanticIntentKind IntentKind,
    ExecutionContourKind ContourKind,
    string ProducerSurface,
    string Reason);

public sealed record CompilerArtifactSeparationProof(
    bool CarrierSeparatedFromSideband,
    bool DescriptorSeparatedFromAuthority,
    bool TypedSlotFactsSeparatedFromLegality,
    bool EvidenceSeparatedFromProductionLowering,
    bool BridgeSeparatedFromExecution,
    IReadOnlyList<string> Notes);

public sealed record VliwCarrierImage(
    int BundleWidth,
    int SlotSizeBytes,
    int BundleSizeBytes,
    IReadOnlyList<HybridCpuInstructionBundle> Bundles,
    byte[] SerializedImage,
    ulong? EmissionBaseAddress,
    CompilerCoreResultHeader Header);

public sealed record VliwCarrierEnvelope(
    VliwCarrierImage Image,
    CompilerEmissionClass EmissionClass,
    CompilerCoreResultHeader Header);

public sealed record CompilerSidebandEnvelope(
    IReadOnlyList<IrBundleAnnotations> BundleAnnotations,
    SidebandRequirement Requirement,
    SidebandPreservationClass PreservationClass,
    bool IsEmptyCompatibilitySideband,
    CompilerCoreResultHeader Header);

public sealed record DescriptorEnvelope(
    ExecutionContourKind ContourKind,
    DescriptorAbiStatus Status,
    IReadOnlyList<object> Descriptors,
    SidebandRequirement SidebandRequirement,
    IReadOnlyList<string> AbiWarnings,
    CompilerCoreResultHeader Header);

public sealed record TypedSlotFactsEnvelope(
    IReadOnlyList<IrTypedSlotBundleFacts> Facts,
    IrTypedSlotPolicyMode RuntimePolicyModeObserved,
    CompilerTypedSlotFactStaging Staging,
    int BundleCount,
    int TypedSlotFactBundleCount,
    bool StructuralEvidenceOnly,
    bool RuntimeLegalityStillRequired,
    CompilerCoreResultHeader Header);

public sealed record IrAdmissibilityAgreementEnvelope(
    IrAdmissibilityAgreement Agreement,
    CompilerEvidenceClass EvidenceClass,
    bool RuntimeLegalityStillRequired,
    CompilerCoreResultHeader Header);

public sealed record RuntimeBridgeEnvelope(
    int ProducerCompilerContractVersion,
    int RuntimeContractVersionObservedAtBuild,
    IrTypedSlotPolicyMode RuntimePolicyModeObserved,
    VliwCarrierEnvelope? Carrier,
    CompilerSidebandEnvelope? Sideband,
    DescriptorEnvelope? Descriptor,
    TypedSlotFactsEnvelope? TypedSlotFacts,
    IrAdmissibilityAgreementEnvelope? StructuralAgreement,
    CompilerEvidenceEnvelope? Evidence,
    bool BridgeIngressPrepared,
    bool RuntimeLegalityAStillRequired,
    bool RuntimeLegalityBStillRequired,
    bool RuntimeCommitStillRequired,
    bool RuntimeRetireStillRequired,
    bool RuntimePublicationStillRequired,
    CompilerCoreResultHeader Header)
{
    public int CompilerContractVersion => ProducerCompilerContractVersion;
}

public sealed record CompilerEvidenceEnvelope(
    IReadOnlyList<CompilerArtifactKind> EvidenceArtifacts,
    CompilerEvidenceClass EvidenceClass,
    string Reason,
    CompilerCoreResultHeader Header);

public sealed record CompilerEmissionPackage(
    CompilerPackageIdentity Identity,
    VliwCarrierEnvelope? Carrier,
    CompilerSidebandEnvelope? Sideband,
    DescriptorEnvelope? Descriptor,
    TypedSlotFactsEnvelope? TypedSlotFacts,
    IrAdmissibilityAgreementEnvelope? StructuralAgreement,
    RuntimeBridgeEnvelope? RuntimeBridgeInput,
    CompilerEvidenceEnvelope Evidence,
    CompilerArtifactSeparationProof SeparationProof,
    CompilerCoreResultHeader Header);

public sealed record CompilerArtifactProjectionOptions(
    SemanticIntentKind IntentKind,
    ExecutionContourKind ContourKind,
    string ProducerSurface,
    string Reason)
{
    public static CompilerArtifactProjectionOptions Compatibility(string producerSurface) =>
        new(
            SemanticIntentKind.Unknown,
            ExecutionContourKind.UnknownRejected,
            producerSurface,
            "Compatibility projection preserves existing compiler products without strengthening authority.");
}

public interface ICompiledProgramEnvelopeAdapter
{
    CompilerEmissionPackage Project(
        HybridCpuCompiledProgram compiledProgram,
        CompilerArtifactProjectionOptions options);
}

public sealed record CompilerArtifactValidationResult(
    [property: Obsolete(
        "Artifact IsValid is an envelope validation predicate only; inspect AuthorityClass/EvidenceClass/ExecutionClaim before any public lowering boundary.",
        false)]
    bool IsValid,
    CompilerArtifactKind ArtifactKind,
    CompilerEvidenceClass EvidenceClass,
    CompilerAuthorityClass AuthorityClass,
    CompilerExecutionClaim ExecutionClaim,
    bool RuntimeLegalityStillRequired,
    IReadOnlyList<string> Diagnostics)
{
    /// <summary>
    /// True when the artifact is structurally valid and still carries no compiler
    /// execution authority. This is the migration-safe predicate for compiler
    /// artifact validation callers.
    /// </summary>
#pragma warning disable CS0618
    public bool IsAuthorityScopedValidation =>
        IsValid &&
        ExecutionClaim == CompilerExecutionClaim.NoExecutionClaim &&
        RuntimeLegalityStillRequired;
#pragma warning restore CS0618

    /// <summary>
    /// True when validation produced diagnostics. Diagnostics are evidence, not
    /// runtime legality or publication authority.
    /// </summary>
    public bool HasValidationDiagnostics => Diagnostics.Count != 0;
}

public interface ICarrierImageValidator
{
    CompilerArtifactValidationResult Validate(VliwCarrierEnvelope carrier);
}

public interface ISidebandEnvelopeValidator
{
    CompilerArtifactValidationResult Validate(CompilerSidebandEnvelope sideband);
}

public interface IDescriptorEnvelopeValidator
{
    CompilerArtifactValidationResult Validate(DescriptorEnvelope descriptor);
}

public interface ITypedSlotFactsEnvelopeValidator
{
    CompilerArtifactValidationResult Validate(TypedSlotFactsEnvelope typedSlotFacts);
}

public interface IEmissionPackageSeparationValidator
{
    CompilerArtifactValidationResult Validate(CompilerEmissionPackage package);
}

public sealed class HybridCpuCompiledProgramEnvelopeAdapter : ICompiledProgramEnvelopeAdapter
{
    public static HybridCpuCompiledProgramEnvelopeAdapter Instance { get; } = new();

    private static readonly CompilerCoreResultHeader CarrierHeader =
        CompilerCoreResultHeader.TransportRequiresRuntimeLegality(
            CompilerAuthorityClass.TransportConstruction,
            CompilerAuthoritySourceKind.CompilerCarrierSerializer,
            CompilerEvidenceClass.StructuralEvidence,
            CompilerPublicationClass.CarrierBytesOnly);

    private static readonly CompilerCoreResultHeader SidebandHeader = new(
        CompilerAuthorityClass.CompilerEvidenceProduction,
        CompilerAuthoritySourceKind.CompilerSidebandProjector,
        CompilerEvidenceClass.DescriptorAbiEvidence,
        CompilerPublicationClass.SidebandOnly,
        CompilerExecutionClaim.NoExecutionClaim,
        CompilerRuntimeAuthorityDependency.RuntimeLegalityARequired |
        CompilerRuntimeAuthorityDependency.RuntimeLegalityBRequired |
        CompilerRuntimeAuthorityDependency.RuntimeExecutionRequired);

    private static readonly CompilerCoreResultHeader StructuralAgreementHeader = new(
        CompilerAuthorityClass.StructuralAgreement,
        CompilerAuthoritySourceKind.CompilerStructuralModel,
        CompilerEvidenceClass.StructuralEvidence,
        CompilerPublicationClass.EvidenceOnly,
        CompilerExecutionClaim.NoExecutionClaim,
        CompilerRuntimeAuthorityDependency.RuntimeLegalityARequired |
        CompilerRuntimeAuthorityDependency.RuntimeLegalityBRequired |
        CompilerRuntimeAuthorityDependency.RuntimeExecutionRequired);

    private HybridCpuCompiledProgramEnvelopeAdapter()
    {
    }

    public CompilerEmissionPackage Project(
        HybridCpuCompiledProgram compiledProgram,
        CompilerArtifactProjectionOptions options)
    {
        ArgumentNullException.ThrowIfNull(compiledProgram);
        ArgumentNullException.ThrowIfNull(options);

        VliwCarrierEnvelope carrier = ProjectCarrier(compiledProgram);
        CompilerSidebandEnvelope sideband = ProjectSideband(compiledProgram);
        DescriptorEnvelope descriptor = ProjectDescriptorEnvelope(sideband, options.ContourKind);
        IrAdmissibilityAgreementEnvelope structuralAgreement = ProjectStructuralAgreement(compiledProgram);
        TypedSlotFactsEnvelope typedSlotFacts = ProjectTypedSlotFacts(compiledProgram);

        List<CompilerArtifactKind> evidenceArtifacts = new List<CompilerArtifactKind>
        {
            CompilerArtifactKind.VliwCarrierImage,
            CompilerArtifactKind.IrBundleAnnotations,
            CompilerArtifactKind.IrAdmissibilityAgreement,
            CompilerArtifactKind.TypedSlotFacts,
            CompilerArtifactKind.RuntimeBridgeEnvelope,
            CompilerArtifactKind.CompilerEvidenceEnvelope
        };

        if (descriptor.Status != DescriptorAbiStatus.None)
        {
            evidenceArtifacts.Add(CompilerArtifactKind.DescriptorAbiPayload);
        }

        CompilerEvidenceEnvelope evidence = new(
            evidenceArtifacts,
            CompilerEvidenceClass.StructuralEvidence,
            "Compatibility package evidence is host/compiler evidence only and is not production lowering authority.",
            StructuralAgreementHeader);

        RuntimeBridgeEnvelope runtimeBridge = ProjectRuntimeBridge(
            compiledProgram,
            carrier,
            sideband,
            descriptor,
            typedSlotFacts,
            structuralAgreement,
            evidence);

        CompilerArtifactSeparationProof separationProof = new(
            CarrierSeparatedFromSideband: true,
            DescriptorSeparatedFromAuthority: true,
            TypedSlotFactsSeparatedFromLegality: true,
            EvidenceSeparatedFromProductionLowering: true,
            BridgeSeparatedFromExecution: true,
            [
                "ProgramImage/lowered bundles are carrier artifacts only.",
                "LoweredBundleAnnotations are sideband artifacts only.",
                "Descriptor sideband is ABI evidence only.",
                "EmissionBaseAddress is compiler metadata, not runtime publication.",
                "Runtime Legality A/B remain required after projection."
            ]);

        CompilerCoreResultHeader packageHeader =
            CompilerCoreResultHeader.TransportRequiresRuntimeLegality(
                CompilerAuthorityClass.TransportConstruction,
                CompilerAuthoritySourceKind.CompilerCarrierSerializer,
                CompilerEvidenceClass.StructuralEvidence,
                CompilerPublicationClass.EvidenceOnly);

        CompilerPackageIdentity identity = new(
            Guid.NewGuid(),
            compiledProgram.ContractVersion,
            options.IntentKind,
            options.ContourKind,
            options.ProducerSurface,
            options.Reason);

        return new(
            identity,
            carrier,
            sideband,
            descriptor,
            typedSlotFacts,
            structuralAgreement,
            runtimeBridge,
            evidence,
            separationProof,
            packageHeader);
    }

    private static VliwCarrierEnvelope ProjectCarrier(HybridCpuCompiledProgram compiledProgram)
    {
        VliwCarrierImage image = new VliwCarrierImage(
            BundleWidth: HybridCpuInstructionBundle.SlotCount,
            SlotSizeBytes: HybridCpuBundleSerializer.BundleSizeBytes / HybridCpuInstructionBundle.SlotCount,
            BundleSizeBytes: HybridCpuBundleSerializer.BundleSizeBytes,
            Bundles: compiledProgram.LoweredBundles.ToArray(),
            SerializedImage: compiledProgram.ProgramImage.ToArray(),
            compiledProgram.EmissionBaseAddress,
            CarrierHeader);

        return new(image, CompilerEmissionClass.CarrierCandidate, CarrierHeader);
    }

    private static CompilerSidebandEnvelope ProjectSideband(HybridCpuCompiledProgram compiledProgram)
    {
        IReadOnlyList<IrBundleAnnotations> annotations = compiledProgram.LoweredBundleAnnotations.ToArray();
        bool emptyCompatibility = annotations.Count == 0 || annotations.All(static annotation => annotation.Count == 0);

        return new(
            annotations,
            SidebandRequirement.OptionalCompatibility,
            emptyCompatibility ? SidebandPreservationClass.EmptyCompatibility : SidebandPreservationClass.PreservedCompilerSideband,
            emptyCompatibility,
            SidebandHeader);
    }

    internal static IReadOnlyList<object> CollectDescriptors(CompilerSidebandEnvelope sideband)
    {
        List<object> descriptors = [];
        foreach (IrBundleAnnotations annotation in sideband.BundleAnnotations)
        {
            for (int slotIndex = 0; slotIndex < annotation.Count; slotIndex++)
            {
                if (!annotation.TryGetInstructionSlotMetadata(slotIndex, out IrInstructionSlotMetadata metadata))
                {
                    continue;
                }

                if (metadata.DmaStreamComputeDescriptor is { } dmaDescriptor)
                {
                    descriptors.Add(dmaDescriptor);
                }

                if (metadata.AcceleratorCommandDescriptor is { } acceleratorDescriptor)
                {
                    descriptors.Add(acceleratorDescriptor);
                }
            }
        }

        return descriptors.AsReadOnly();
    }

    private static DescriptorEnvelope ProjectDescriptorEnvelope(
        CompilerSidebandEnvelope sideband, ExecutionContourKind contourKind)
    {
        IReadOnlyList<object> descriptors = CollectDescriptors(sideband);
        DescriptorAbiStatus status = descriptors.Count == 0
            ? DescriptorAbiStatus.None
            : DescriptorAbiStatus.ValidTransportDescriptor;

        return new(
            contourKind,
            status,
            descriptors,
            descriptors.Count == 0 ? SidebandRequirement.OptionalCompatibility : SidebandRequirement.RequiredForDescriptorSubmit,
            Array.Empty<string>(),
            new CompilerCoreResultHeader(
                CompilerAuthorityClass.DescriptorAbiConstruction,
                CompilerAuthoritySourceKind.CompilerAbiValidator,
                CompilerEvidenceClass.DescriptorAbiEvidence,
                CompilerPublicationClass.DescriptorOnly,
                CompilerExecutionClaim.NoExecutionClaim,
                CompilerRuntimeAuthorityDependency.RuntimeLegalityARequired |
                CompilerRuntimeAuthorityDependency.RuntimeLegalityBRequired |
                CompilerRuntimeAuthorityDependency.RuntimeExecutionRequired));
    }

    private static IrAdmissibilityAgreementEnvelope ProjectStructuralAgreement(
        HybridCpuCompiledProgram compiledProgram) =>
        new(
            compiledProgram.AdmissibilityAgreement,
            CompilerEvidenceClass.StructuralEvidence,
            RuntimeLegalityStillRequired: true,
            StructuralAgreementHeader);

    private static TypedSlotFactsEnvelope ProjectTypedSlotFacts(HybridCpuCompiledProgram compiledProgram) =>
        CreateTypedSlotFactsEnvelope(compiledProgram);

    private static TypedSlotFactsEnvelope CreateTypedSlotFactsEnvelope(HybridCpuCompiledProgram compiledProgram)
    {
        IReadOnlyList<IrTypedSlotBundleFacts> facts = compiledProgram
            .AdmissibilityAgreement
            .BundleResults
            .Select(static result => result.TypedSlotFacts)
            .ToArray();

        CompilerTypedSlotFactStaging staging = compiledProgram.AdmissibilityAgreement.TypedSlotEmittedBundleCount == 0
            ? CompilerTypedSlotFactStaging.MissingCompatibility
            : compiledProgram.AdmissibilityAgreement.AllTypedSlotFactsValid
                ? CompilerTypedSlotFactStaging.PresentValidated
                : CompilerTypedSlotFactStaging.PresentQuarantined;

        return new(
            facts,
            IrTypedSlotPolicyMode.CompatibilityValidation,
            staging,
            compiledProgram.BundleCount,
            compiledProgram.AdmissibilityAgreement.TypedSlotEmittedBundleCount,
            StructuralEvidenceOnly: true,
            RuntimeLegalityStillRequired: true,
            new CompilerCoreResultHeader(
                CompilerAuthorityClass.TypedSlotFactProduction,
                CompilerAuthoritySourceKind.RuntimeOwnedPolicyReference,
                CompilerEvidenceClass.TypedSlotEvidence,
                CompilerPublicationClass.FactsOnly,
                CompilerExecutionClaim.NoExecutionClaim,
                CompilerRuntimeAuthorityDependency.RuntimeLegalityARequired |
                CompilerRuntimeAuthorityDependency.RuntimeLegalityBRequired |
                CompilerRuntimeAuthorityDependency.RuntimeExecutionRequired));
    }

    private static RuntimeBridgeEnvelope ProjectRuntimeBridge(
        HybridCpuCompiledProgram compiledProgram,
        VliwCarrierEnvelope carrier,
        CompilerSidebandEnvelope sideband,
        DescriptorEnvelope descriptor,
        TypedSlotFactsEnvelope typedSlotFacts,
        IrAdmissibilityAgreementEnvelope structuralAgreement,
        CompilerEvidenceEnvelope evidence) =>
        new(
            ProducerCompilerContractVersion: compiledProgram.ContractVersion,
            RuntimeContractVersionObservedAtBuild: HybridCpuCompilerContract.Version,
            RuntimePolicyModeObserved: IrTypedSlotPolicyMode.CompatibilityValidation,
            carrier,
            sideband,
            descriptor,
            typedSlotFacts,
            structuralAgreement,
            evidence,
            BridgeIngressPrepared: true,
            RuntimeLegalityAStillRequired: true,
            RuntimeLegalityBStillRequired: true,
            RuntimeCommitStillRequired: true,
            RuntimeRetireStillRequired: true,
            RuntimePublicationStillRequired: true,
            new CompilerCoreResultHeader(
                CompilerAuthorityClass.RuntimeBridgePreparation,
                CompilerAuthoritySourceKind.RuntimeContractObservation,
                CompilerEvidenceClass.RuntimeContractObservationEvidence,
                CompilerPublicationClass.RuntimeBridgeEnvelopeOnly,
                CompilerExecutionClaim.NoExecutionClaim,
                CompilerRuntimeAuthorityDependency.RuntimeLegalityARequired |
                CompilerRuntimeAuthorityDependency.RuntimeLegalityBRequired |
                CompilerRuntimeAuthorityDependency.RuntimeExecutionRequired));
}

public sealed class CarrierImageValidator : ICarrierImageValidator
{
    public static CarrierImageValidator Instance { get; } = new();

    private CarrierImageValidator()
    {
    }

    public CompilerArtifactValidationResult Validate(VliwCarrierEnvelope carrier)
    {
        ArgumentNullException.ThrowIfNull(carrier);
        const int size = HybridCpuBundleSerializer.BundleSizeBytes;
        VliwCarrierImage image = carrier.Image;
        bool sizeMatches = image is { SerializedImage: not null, Bundles: not null } &&
            image.BundleWidth == HybridCpuInstructionBundle.SlotCount &&
            image.BundleSizeBytes == size && image.SlotSizeBytes == size / HybridCpuInstructionBundle.SlotCount &&
            image.SerializedImage.LongLength == (long)image.Bundles.Count * size;
        if (sizeMatches && image is { Bundles: not null, SerializedImage: not null })
        {
            Span<byte> expected = stackalloc byte[size];
            for (int i = 0; i < image.Bundles.Count; i++)
            {
                expected.Clear();
                if (!image.Bundles[i].TryWriteBytes(expected) ||
                    !expected.SequenceEqual(image.SerializedImage.AsSpan(i * size, size)))
                {
                    sizeMatches = false;
                    break;
                }
            }
        }

        return new(
            sizeMatches,
            CompilerArtifactKind.VliwCarrierImage,
            CompilerEvidenceClass.StructuralEvidence,
            CompilerAuthorityClass.TransportConstruction,
            CompilerExecutionClaim.NoExecutionClaim,
            RuntimeLegalityStillRequired: true,
            sizeMatches
                ? Array.Empty<string>()
                : ["Carrier geometry or serialized bytes differ from the ordered compiler bundles."]);
    }
}

public sealed class SidebandEnvelopeValidator : ISidebandEnvelopeValidator
{
    public static SidebandEnvelopeValidator Instance { get; } = new();

    private SidebandEnvelopeValidator()
    {
    }

    public CompilerArtifactValidationResult Validate(CompilerSidebandEnvelope sideband)
    {
        ArgumentNullException.ThrowIfNull(sideband);
        bool valid = Enum.IsDefined(sideband.Requirement) && Enum.IsDefined(sideband.PreservationClass) &&
            sideband.BundleAnnotations is { } rows &&
            rows.All(row => row is not null && row.Count <= HybridCpuInstructionBundle.SlotCount) &&
            sideband.IsEmptyCompatibilitySideband == rows.All(row => row.Count == 0) &&
            (sideband.Requirement != SidebandRequirement.Forbidden || rows.Count == 0) &&
            (sideband.Requirement is SidebandRequirement.OptionalCompatibility or SidebandRequirement.Forbidden ||
             !sideband.IsEmptyCompatibilitySideband) &&
            (sideband.IsEmptyCompatibilitySideband
                ? sideband.PreservationClass is SidebandPreservationClass.EmptyCompatibility or SidebandPreservationClass.None
                : sideband.PreservationClass == SidebandPreservationClass.PreservedCompilerSideband);

        return new(
            valid,
            CompilerArtifactKind.IrBundleAnnotations,
            CompilerEvidenceClass.DescriptorAbiEvidence,
            CompilerAuthorityClass.CompilerEvidenceProduction,
            CompilerExecutionClaim.NoExecutionClaim,
            RuntimeLegalityStillRequired: true,
            valid
                ? Array.Empty<string>()
                : ["Sideband requirement, preservation class or bundle annotations disagree."]);
    }
}

public sealed class DescriptorEnvelopeValidator : IDescriptorEnvelopeValidator
{
    public static DescriptorEnvelopeValidator Instance { get; } = new();

    private DescriptorEnvelopeValidator()
    {
    }

    public CompilerArtifactValidationResult Validate(DescriptorEnvelope descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        bool valid = Enum.IsDefined(descriptor.Status) && Enum.IsDefined(descriptor.SidebandRequirement) &&
            descriptor.Descriptors is { } rows && rows.All(row => row is not null) &&
            (descriptor.Status != DescriptorAbiStatus.None || rows.Count == 0) &&
            (descriptor.Status != DescriptorAbiStatus.ValidTransportDescriptor ||
             rows.Count > 0 && descriptor.SidebandRequirement != SidebandRequirement.Forbidden);

        return new(
            valid,
            CompilerArtifactKind.DescriptorAbiPayload,
            CompilerEvidenceClass.DescriptorAbiEvidence,
            CompilerAuthorityClass.DescriptorAbiConstruction,
            CompilerExecutionClaim.NoExecutionClaim,
            RuntimeLegalityStillRequired: true,
            valid
                ? Array.Empty<string>()
                : ["Descriptor ABI validation failed; descriptor status is not execution authority."]);
    }
}

public sealed class TypedSlotFactsEnvelopeValidator : ITypedSlotFactsEnvelopeValidator
{
    public static TypedSlotFactsEnvelopeValidator Instance { get; } = new();

    private TypedSlotFactsEnvelopeValidator()
    {
    }

    public CompilerArtifactValidationResult Validate(TypedSlotFactsEnvelope typedSlotFacts)
    {
        ArgumentNullException.ThrowIfNull(typedSlotFacts);
        bool valid = typedSlotFacts.StructuralEvidenceOnly && typedSlotFacts.RuntimeLegalityStillRequired &&
            Enum.IsDefined(typedSlotFacts.RuntimePolicyModeObserved) && Enum.IsDefined(typedSlotFacts.Staging) &&
            typedSlotFacts.Facts is { } facts && typedSlotFacts.BundleCount >= 0 &&
            (facts.Count == typedSlotFacts.BundleCount ||
             facts.Count == 0 && typedSlotFacts.Staging == CompilerTypedSlotFactStaging.MissingCompatibility) &&
            typedSlotFacts.TypedSlotFactBundleCount == facts.Count(fact => !fact.IsEmpty) &&
            (typedSlotFacts.Staging != CompilerTypedSlotFactStaging.MissingCompatibility ||
             typedSlotFacts.TypedSlotFactBundleCount == 0) &&
            (typedSlotFacts.Staging != CompilerTypedSlotFactStaging.PresentValidated ||
             typedSlotFacts.TypedSlotFactBundleCount > 0);

        return new(
            valid,
            CompilerArtifactKind.TypedSlotFacts,
            CompilerEvidenceClass.TypedSlotEvidence,
            CompilerAuthorityClass.TypedSlotFactProduction,
            CompilerExecutionClaim.NoExecutionClaim,
            RuntimeLegalityStillRequired: true,
            valid
                ? Array.Empty<string>()
                : ["Typed-slot rows, emitted count, staging or runtime authority flags disagree."]);
    }
}

public sealed class EmissionPackageSeparationValidator : IEmissionPackageSeparationValidator
{
    public static EmissionPackageSeparationValidator Instance { get; } = new();

    private EmissionPackageSeparationValidator()
    {
    }

    public CompilerArtifactValidationResult Validate(CompilerEmissionPackage package)
    {
        ArgumentNullException.ThrowIfNull(package);
        bool valid =
            package.SeparationProof.CarrierSeparatedFromSideband &&
            package.SeparationProof.DescriptorSeparatedFromAuthority &&
            package.SeparationProof.TypedSlotFactsSeparatedFromLegality &&
            package.SeparationProof.EvidenceSeparatedFromProductionLowering &&
            package.SeparationProof.BridgeSeparatedFromExecution;

        return new(
            valid,
            CompilerArtifactKind.CompilerEvidenceEnvelope,
            CompilerEvidenceClass.NoFallbackEvidence,
            CompilerAuthorityClass.CompilerEvidenceProduction,
            CompilerExecutionClaim.NoExecutionClaim,
            RuntimeLegalityStillRequired: true,
            valid
                ? Array.Empty<string>()
                : ["Artifact separation proof is incomplete; package cannot be treated as authority."]);
    }
}
