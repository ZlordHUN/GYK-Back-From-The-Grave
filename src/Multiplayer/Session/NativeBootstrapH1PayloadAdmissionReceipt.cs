using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Reflection;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// H1's reduced construction evidence. The immutable backing-image graph
    /// remains the same reviewed native image, while this receipt separately
    /// names methods actually executed by the adapted H1 route and methods
    /// represented only by exact raw-image semantics because their callsites
    /// are replaced by owned adapters.
    /// </summary>
    internal sealed class NativeBootstrapH1ConstructionAdmissionReceipt
    {
        private readonly ReadOnlyCollection<MethodBase> activeExecutedMethods;
        private readonly ReadOnlyCollection<MethodBase> semanticOnlyMethods;
        private readonly ReadOnlyCollection<MethodBase> adaptedTargets;

        internal NativeBootstrapH1ConstructionBackingEvidence BackingEvidence { get; }
        internal NativeBootstrapNativeConstructionImageAdmissionReceipt
            ImageAdmissionReceipt => BackingEvidence?.ImageAdmissionReceipt;
        internal IReadOnlyList<MethodBase> ActiveExecutedMethods =>
            activeExecutedMethods;
        internal IReadOnlyList<MethodBase> SemanticOnlyMethods => semanticOnlyMethods;
        internal IReadOnlyList<MethodBase> AdaptedTargets => adaptedTargets;
        internal string PatchGraphFingerprint { get; }
        internal string HarmonyOwnerId { get; }

        internal NativeBootstrapH1ConstructionAdmissionReceipt(
            NativeBootstrapH1ConstructionBackingEvidence backingEvidence,
            MethodBase[] activeMethods, MethodBase[] semanticOnly,
            MethodBase[] exactAdaptedTargets, string patchGraphFingerprint,
            string harmonyOwnerId)
        {
            BackingEvidence = backingEvidence ??
                throw new ArgumentNullException(nameof(backingEvidence));
            activeExecutedMethods = new ReadOnlyCollection<MethodBase>(
                (MethodBase[])(activeMethods ?? throw new ArgumentNullException(
                    nameof(activeMethods))).Clone());
            semanticOnlyMethods = new ReadOnlyCollection<MethodBase>(
                (MethodBase[])(semanticOnly ?? throw new ArgumentNullException(
                    nameof(semanticOnly))).Clone());
            adaptedTargets = new ReadOnlyCollection<MethodBase>(
                (MethodBase[])(exactAdaptedTargets ?? throw new ArgumentNullException(
                    nameof(exactAdaptedTargets))).Clone());
            PatchGraphFingerprint = string.IsNullOrWhiteSpace(patchGraphFingerprint)
                ? throw new ArgumentException("An exact H1 patch graph is required.",
                    nameof(patchGraphFingerprint))
                : patchGraphFingerprint;
            HarmonyOwnerId = string.IsNullOrWhiteSpace(harmonyOwnerId)
                ? throw new ArgumentException("An exact Harmony owner is required.",
                    nameof(harmonyOwnerId))
                : harmonyOwnerId;
        }
    }

    /// <summary>
    /// Whole-payload H1 admission. It is intentionally not interchangeable
    /// with the legacy strict native payload pin: cache generation, shape and
    /// encode evidence, construction receipt, and exact owner/fingerprint are
    /// all part of this single immutable identity.
    /// </summary>
    internal sealed class NativeBootstrapH1PayloadAdmissionReceipt
    {
        internal NativeCampaignBootstrapIngress.NativePayloadShapes Shapes { get; }
        internal long ShapeCacheGeneration { get; }
        internal object ShapeSnapshotIdentity { get; }
        internal NativeBootstrapEncodeShapeAdmission.NativeBootstrapEncodeShapeEvidence
            EncodeShapeEvidence { get; }
        internal NativeBootstrapH1ConstructionBackingEvidence ConstructionBacking { get; }
        internal NativeBootstrapH1ConstructionAdmissionReceipt Construction { get; }
        internal NativeBootstrapH1SerializerClosureReceipt SerializerClosure { get; }
        internal string PatchGraphFingerprint { get; }
        internal string HarmonyOwnerId { get; }

        internal NativeBootstrapH1PayloadAdmissionReceipt(
            NativeCampaignBootstrapIngress.NativePayloadShapes shapes,
            long shapeCacheGeneration, object shapeSnapshotIdentity,
            NativeBootstrapH1ConstructionBackingEvidence constructionBacking,
            NativeBootstrapH1ConstructionAdmissionReceipt construction,
            NativeBootstrapH1SerializerClosureReceipt serializerClosure,
            string patchGraphFingerprint, string harmonyOwnerId)
        {
            Shapes = shapes ?? throw new ArgumentNullException(nameof(shapes));
            if (shapeCacheGeneration <= 0L)
                throw new ArgumentOutOfRangeException(nameof(shapeCacheGeneration));
            ShapeCacheGeneration = shapeCacheGeneration;
            ShapeSnapshotIdentity = shapeSnapshotIdentity ??
                throw new ArgumentNullException(nameof(shapeSnapshotIdentity));
            EncodeShapeEvidence = shapes.EncodeShapeEvidence ??
                throw new ArgumentException("The retained encode evidence is missing.",
                    nameof(shapes));
            ConstructionBacking = shapes.H1ConstructionBacking ?? constructionBacking ??
                throw new ArgumentException("The H1 raw-image construction evidence is missing.",
                    nameof(constructionBacking));
            Construction = construction ??
                throw new ArgumentNullException(nameof(construction));
            SerializerClosure = serializerClosure ??
                throw new ArgumentNullException(nameof(serializerClosure));
            if (!ReferenceEquals(Construction.BackingEvidence, ConstructionBacking) ||
                !ReferenceEquals(Construction.ImageAdmissionReceipt,
                    ConstructionBacking.ImageAdmissionReceipt) ||
                !string.Equals(Construction.PatchGraphFingerprint,
                    patchGraphFingerprint, StringComparison.Ordinal) ||
                !string.Equals(Construction.HarmonyOwnerId, harmonyOwnerId,
                    StringComparison.Ordinal))
                throw new ArgumentException("The H1 construction receipt is bound to another backing image.",
                    nameof(construction));
            PatchGraphFingerprint = string.IsNullOrWhiteSpace(patchGraphFingerprint)
                ? throw new ArgumentException("An exact H1 aggregate graph is required.",
                    nameof(patchGraphFingerprint))
                : patchGraphFingerprint;
            HarmonyOwnerId = string.IsNullOrWhiteSpace(harmonyOwnerId)
                ? throw new ArgumentException("An exact Harmony owner is required.",
                    nameof(harmonyOwnerId))
                : harmonyOwnerId;
        }

        internal bool IsExactShape(NativeCampaignBootstrapIngress.NativePayloadShapes
            candidate, long generation, object snapshotIdentity) =>
            ReferenceEquals(Shapes, candidate) &&
            ShapeCacheGeneration == generation &&
            ReferenceEquals(ShapeSnapshotIdentity, snapshotIdentity) &&
            ReferenceEquals(EncodeShapeEvidence, candidate?.EncodeShapeEvidence) &&
            ReferenceEquals(ConstructionBacking, candidate?.H1ConstructionBacking) &&
            ReferenceEquals(Construction.ImageAdmissionReceipt,
                candidate?.H1ConstructionBacking?.ImageAdmissionReceipt) &&
            ReferenceEquals(Construction.BackingEvidence, ConstructionBacking) &&
            string.Equals(Construction.PatchGraphFingerprint,
                PatchGraphFingerprint, StringComparison.Ordinal) &&
            string.Equals(Construction.HarmonyOwnerId, HarmonyOwnerId,
                StringComparison.Ordinal);
    }
}
