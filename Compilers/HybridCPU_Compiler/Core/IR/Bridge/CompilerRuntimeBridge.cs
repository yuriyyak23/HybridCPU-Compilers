using System;
using System.Collections.Generic;
using System.Linq;
using HybridCPU.Compiler.Core.IR.Artifacts;
using HybridCPU.Compiler.Core.IR.Authority;

namespace HybridCPU.Compiler.Core.IR.Bridge;

public enum TypedSlotFactStaging
{
    MissingCompatibility = 0,
    PresentUnvalidated,
    PresentValidated,
    PresentQuarantined,
    RejectedByRuntimeBridge,
    FutureRequiredForAdmission
}

public enum BridgeIngressStatus
{
    Unknown = 0,
    BridgeIngressAccepted,
    BridgeIngressRejected,
    VersionRejected,
    AgreementFailure,
    SidebandRejected,
    DescriptorRejected,
    TypedSlotFactsRejected,
    Quarantined,
    CompatibilityAcceptedMissingFacts,
    CompatibilityRecordedWithoutValidation
}

public sealed record BridgeAcceptanceReport(
    BridgeIngressStatus Status,
    bool RuntimeLegalityAStillRequired,
    bool RuntimeLegalityBStillRequired,
    bool RuntimeCommitStillRequired,
    bool RuntimeRetireStillRequired,
    bool RuntimePublicationStillRequired,
    string Reason);

public sealed record CompilerContractView(
    int ProducerCompilerContractVersion,
    int RuntimeContractVersionObserved,
    IrTypedSlotPolicyMode RuntimePolicyModeObserved,
    int SupportedBundleWidth,
    int SupportedBundleSizeBytes,
    int SupportedSidebandEnvelopeVersion,
    IReadOnlyList<string> SupportedDescriptorAbiVersions,
    IReadOnlyList<string> KnownFutureGatedContours);

public interface ICompilerRuntimeBridge
{
    BridgeAcceptanceReport DeclareCompilerContractVersion(CompilerContractView contract);

    BridgeAcceptanceReport AcceptSideband(CompilerSidebandEnvelope sideband);

    BridgeAcceptanceReport AcceptDescriptor(DescriptorEnvelope descriptor);

    BridgeAcceptanceReport AcceptTypedSlotFacts(TypedSlotFactsEnvelope facts);

    BridgeAcceptanceReport AcceptEmissionPackage(CompilerEmissionPackage package);
}

public sealed class CompilerRuntimeBridge : ICompilerRuntimeBridge
{
    public static CompilerRuntimeBridge Instance { get; } = new();

    private CompilerRuntimeBridge()
    {
    }

    public BridgeAcceptanceReport DeclareCompilerContractVersion(CompilerContractView contract)
    {
        ArgumentNullException.ThrowIfNull(contract);
        if (contract.ProducerCompilerContractVersion != HybridCpuCompilerContract.Version ||
            contract.ProducerCompilerContractVersion != contract.RuntimeContractVersionObserved)
        {
            return Rejected(
                BridgeIngressStatus.VersionRejected,
                "Compiler contract version mismatch rejects bridge ingress before runtime authority.");
        }

        return Accepted("Compiler contract version is compatible; runtime legality remains runtime-owned.");
    }

    public BridgeAcceptanceReport AcceptSideband(CompilerSidebandEnvelope sideband)
    {
        ArgumentNullException.ThrowIfNull(sideband);
        if (!SidebandEnvelopeValidator.Instance.Validate(sideband).IsAuthorityScopedValidation)
        {
            return Rejected(
                BridgeIngressStatus.SidebandRejected,
                "Sideband is incompatible with its declared transport policy.");
        }

        return Accepted("Sideband ingress accepted as transport evidence only.");
    }

    public BridgeAcceptanceReport AcceptDescriptor(DescriptorEnvelope descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        if (descriptor.Status is not (DescriptorAbiStatus.None or DescriptorAbiStatus.ValidTransportDescriptor) ||
            !DescriptorEnvelopeValidator.Instance.Validate(descriptor).IsAuthorityScopedValidation)
        {
            return Rejected(
                BridgeIngressStatus.DescriptorRejected,
                "Descriptor ABI rejected before runtime legality.");
        }

        return Accepted("Descriptor ingress accepted as ABI evidence only.");
    }

    public BridgeAcceptanceReport AcceptTypedSlotFacts(TypedSlotFactsEnvelope facts)
    {
        ArgumentNullException.ThrowIfNull(facts);
        if (!TypedSlotFactsEnvelopeValidator.Instance.Validate(facts).IsAuthorityScopedValidation ||
            facts.RuntimePolicyModeObserved == IrTypedSlotPolicyMode.RequiredForAdmission ||
            facts.RuntimePolicyModeObserved == IrTypedSlotPolicyMode.StrictVerification &&
            facts.Staging is TypedSlotFactStaging.MissingCompatibility or TypedSlotFactStaging.PresentUnvalidated)
            return Rejected(BridgeIngressStatus.TypedSlotFactsRejected,
                "Typed-slot evidence is inconsistent or incompatible with the observed runtime policy.");

        return facts.Staging switch
        {
            TypedSlotFactStaging.MissingCompatibility => new BridgeAcceptanceReport(
                BridgeIngressStatus.CompatibilityAcceptedMissingFacts,
                RuntimeLegalityAStillRequired: true,
                RuntimeLegalityBStillRequired: true,
                RuntimeCommitStillRequired: true,
                RuntimeRetireStillRequired: true,
                RuntimePublicationStillRequired: true,
                "Missing typed-slot facts are compatibility-only and weaker than validated facts."),

            TypedSlotFactStaging.PresentValidated => Accepted(
                "Validated typed-slot facts are structural evidence only; runtime Stage A/B still required."),

            TypedSlotFactStaging.PresentUnvalidated => new BridgeAcceptanceReport(
                BridgeIngressStatus.CompatibilityRecordedWithoutValidation,
                RuntimeLegalityAStillRequired: true,
                RuntimeLegalityBStillRequired: true,
                RuntimeCommitStillRequired: true,
                RuntimeRetireStillRequired: true,
                RuntimePublicationStillRequired: true,
                "Present facts recorded without validation are not runtime legality."),

            TypedSlotFactStaging.PresentQuarantined => Rejected(
                BridgeIngressStatus.Quarantined,
                "Typed-slot facts are quarantined; bridge ingress is not runtime legality."),

            TypedSlotFactStaging.RejectedByRuntimeBridge => Rejected(
                BridgeIngressStatus.TypedSlotFactsRejected,
                "Typed-slot facts rejected by bridge before runtime legality."),

            TypedSlotFactStaging.FutureRequiredForAdmission => Rejected(
                BridgeIngressStatus.BridgeIngressRejected,
                "Required-for-admission is a future runtime-owned policy seam, not compiler-owned policy."),

            _ => Rejected(
                BridgeIngressStatus.BridgeIngressRejected,
                "Unknown typed-slot fact staging fails closed.")
        };
    }

    public BridgeAcceptanceReport AcceptEmissionPackage(CompilerEmissionPackage package)
    {
        ArgumentNullException.ThrowIfNull(package);
        if (package.Identity is null || package.SeparationProof is null || package.Evidence is null ||
            !EmissionPackageSeparationValidator.Instance.Validate(package).IsAuthorityScopedValidation)
            return Rejected(BridgeIngressStatus.BridgeIngressRejected, "Package identity or artifact separation is incomplete.");
        BridgeAcceptanceReport contractReport = DeclareCompilerContractVersion(
            new CompilerContractView(
                package.Identity.CompilerContractVersion,
                package.RuntimeBridgeInput?.RuntimeContractVersionObservedAtBuild ?? HybridCpuCompilerContract.Version,
                package.RuntimeBridgeInput?.RuntimePolicyModeObserved ?? IrTypedSlotPolicyMode.CompatibilityValidation,
                SupportedBundleWidth: package.Carrier?.Image?.BundleWidth ?? 0,
                SupportedBundleSizeBytes: package.Carrier?.Image?.BundleSizeBytes ?? 0,
                SupportedSidebandEnvelopeVersion: 1,
                SupportedDescriptorAbiVersions: ["compat-v1"],
                KnownFutureGatedContours: Array.Empty<string>()));

        if (contractReport.Status == BridgeIngressStatus.VersionRejected)
        {
            return contractReport;
        }

        if (package.RuntimeBridgeInput is { } bridge &&
            (!bridge.BridgeIngressPrepared || !bridge.RuntimeLegalityAStillRequired ||
             !bridge.RuntimeLegalityBStillRequired || !bridge.RuntimeCommitStillRequired ||
             !bridge.RuntimeRetireStillRequired || !bridge.RuntimePublicationStillRequired ||
             bridge.ProducerCompilerContractVersion != package.Identity.CompilerContractVersion ||
             bridge.Carrier != package.Carrier || bridge.Sideband != package.Sideband ||
             bridge.Descriptor != package.Descriptor || bridge.TypedSlotFacts != package.TypedSlotFacts ||
             bridge.StructuralAgreement != package.StructuralAgreement || bridge.Evidence != package.Evidence ||
             !Enum.IsDefined(bridge.RuntimePolicyModeObserved) ||
             bridge.RuntimePolicyModeObserved == IrTypedSlotPolicyMode.RequiredForAdmission))
            return Rejected(BridgeIngressStatus.BridgeIngressRejected,
                "Prepared bridge input differs from the package or bypasses runtime authority.");

        if (package.Carrier is { } carrier &&
            !CarrierImageValidator.Instance.Validate(carrier).IsAuthorityScopedValidation)
            return Rejected(BridgeIngressStatus.BridgeIngressRejected, "Carrier bytes or bundle geometry are invalid.");
        int? count = package.Carrier?.Image.Bundles.Count;
        if (package.Sideband is { } sideband)
        {
            BridgeAcceptanceReport report = AcceptSideband(sideband);
            if (report.Status != BridgeIngressStatus.BridgeIngressAccepted) return report;
            if (count.HasValue && sideband.BundleAnnotations.Count != 0 && sideband.BundleAnnotations.Count != count)
                return Rejected(BridgeIngressStatus.SidebandRejected, "Sideband must align with carrier bundles.");
        }
        if (package.Descriptor is { } descriptor)
        {
            BridgeAcceptanceReport report = AcceptDescriptor(descriptor);
            if (report.Status != BridgeIngressStatus.BridgeIngressAccepted) return report;
            if (descriptor.ContourKind != package.Identity.ContourKind ||
                descriptor.SidebandRequirement is not (SidebandRequirement.OptionalCompatibility or SidebandRequirement.Forbidden) &&
                package.Sideband is not { IsEmptyCompatibilitySideband: false })
                return Rejected(BridgeIngressStatus.DescriptorRejected, "Descriptor contour or required sideband is missing.");
        }
        if (package.Sideband is { } transport &&
            !HybridCpuCompiledProgramEnvelopeAdapter.CollectDescriptors(transport)
                .SequenceEqual(package.Descriptor?.Descriptors ?? Array.Empty<object>()))
            return Rejected(BridgeIngressStatus.DescriptorRejected,
                "Descriptor order or payload differs from the compiler sideband.");
        if (package.StructuralAgreement is { } structural &&
            (!structural.RuntimeLegalityStillRequired || structural.Agreement?.BundleResults is null ||
             structural.Agreement.BundleResults.Any(row => row is null) ||
             count.HasValue && structural.Agreement.TotalBundleCount != count))
            return Rejected(BridgeIngressStatus.AgreementFailure, "Structural agreement is inconsistent with carrier ownership.");

        if (package.TypedSlotFacts is { } facts)
        {
            BridgeAcceptanceReport factsReport = AcceptTypedSlotFacts(facts);
            if (factsReport.Status is BridgeIngressStatus.TypedSlotFactsRejected
                or BridgeIngressStatus.BridgeIngressRejected
                or BridgeIngressStatus.Quarantined)
            {
                return factsReport;
            }
            if (count.HasValue && facts.BundleCount != count ||
                package.RuntimeBridgeInput is { } input && input.RuntimePolicyModeObserved != facts.RuntimePolicyModeObserved ||
                package.StructuralAgreement is { Agreement: { } agreement } &&
                (facts.BundleCount != agreement.TotalBundleCount ||
                 facts.TypedSlotFactBundleCount != agreement.TypedSlotEmittedBundleCount ||
                 facts.Facts.Count != 0 && !facts.Facts.SequenceEqual(agreement.BundleResults.Select(row => row.TypedSlotFacts)) ||
                 facts.Staging == TypedSlotFactStaging.PresentValidated && !agreement.AllTypedSlotFactsValid))
                return Rejected(BridgeIngressStatus.AgreementFailure, "Typed-slot evidence differs from the structural agreement.");
            return factsReport;
        }
        if (package.RuntimeBridgeInput?.RuntimePolicyModeObserved == IrTypedSlotPolicyMode.StrictVerification ||
            package.StructuralAgreement?.Agreement.TypedSlotEmittedBundleCount > 0)
            return Rejected(BridgeIngressStatus.TypedSlotFactsRejected, "Required typed-slot evidence is absent.");
        return new(BridgeIngressStatus.CompatibilityAcceptedMissingFacts, true, true, true, true, true,
            "The package has no typed-slot envelope and remains compatibility-only.");
    }

    private static BridgeAcceptanceReport Accepted(string reason) =>
        new(
            BridgeIngressStatus.BridgeIngressAccepted,
            RuntimeLegalityAStillRequired: true,
            RuntimeLegalityBStillRequired: true,
            RuntimeCommitStillRequired: true,
            RuntimeRetireStillRequired: true,
            RuntimePublicationStillRequired: true,
            reason);

    private static BridgeAcceptanceReport Rejected(BridgeIngressStatus status, string reason) =>
        new(
            status,
            RuntimeLegalityAStillRequired: true,
            RuntimeLegalityBStillRequired: true,
            RuntimeCommitStillRequired: true,
            RuntimeRetireStillRequired: true,
            RuntimePublicationStillRequired: true,
            reason);
}
