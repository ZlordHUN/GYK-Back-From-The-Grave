using System;
using System.Collections.Generic;
using System.Text;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    /// <summary>
    /// The kind of boundary at which ownership-classified state can change.
    /// </summary>
    public enum StateBoundaryKind
    {
        NetworkEgress,
        NetworkIngress,
        PersistenceWrite,
        PersistenceRead,
        GenericMutationPrimitive,
        GenericReadPrimitive,
        AuthorityAdmission
    }

    /// <summary>
    /// The deterministic behaviour a boundary exhibits when a key or field is
    /// not classified. The enumeration deliberately cannot express "apply the
    /// value anyway", so a boundary can never declare an unsafe fallback.
    /// </summary>
    public enum StateBoundaryFallback
    {
        RejectAndReport,
        IgnoreAndReport,
        RetainCurrentAndReport,
        RecomputeAndReport
    }

    public enum StateBoundaryDiagnosticCode
    {
        EmptyId,
        DuplicateId,
        EmptyDescription,
        NoSurfaces,
        NoOwnershipKinds,
        UnstorableOwnershipKind,
        EmptySourceFile,
        EmptySiteToken,
        EmptyFallbackToken,
        SourceFileMissing,
        SiteTokenMissing,
        FallbackTokenMissing,
        SurfaceNotEnumerated,
        OwnershipKindNotEnumerated,
        NoMutationPrimitiveEnumerated,
        NoPersistenceBoundaryEnumerated,
        NoNetworkBoundaryEnumerated
    }

    /// <summary>
    /// One enumerated production boundary or supporting policy/helper site.
    /// Nothing here is discovered dynamically: the enumeration is the
    /// inventory, and an audit proves its declared source tokens still exist.
    /// A helper entry alone does not prove a live caller or authority gate.
    /// </summary>
    public sealed class StateBoundaryEntry
    {
        private readonly StateOwnershipSurface[] surfaces;
        private readonly StateOwnershipKind[] ownershipKinds;

        internal StateBoundaryEntry(
            string id,
            StateBoundaryKind kind,
            StateOwnershipSurface[] surfaces,
            StateOwnershipKind[] ownershipKinds,
            StateBoundaryFallback fallback,
            bool recursesIntoContextualSplit,
            string sourceFile,
            string siteToken,
            string fallbackToken,
            string description)
        {
            Id = id ?? string.Empty;
            Kind = kind;
            this.surfaces = surfaces == null ? new StateOwnershipSurface[0] :
                (StateOwnershipSurface[])surfaces.Clone();
            this.ownershipKinds = ownershipKinds == null ? new StateOwnershipKind[0] :
                (StateOwnershipKind[])ownershipKinds.Clone();
            Fallback = fallback;
            RecursesIntoContextualSplit = recursesIntoContextualSplit;
            SourceFile = sourceFile ?? string.Empty;
            SiteToken = siteToken ?? string.Empty;
            FallbackToken = fallbackToken ?? string.Empty;
            Description = description ?? string.Empty;
        }

        public string Id { get; }
        public StateBoundaryKind Kind { get; }
        public StateOwnershipSurface[] Surfaces => (StateOwnershipSurface[])surfaces.Clone();
        public StateOwnershipKind[] OwnershipKinds => (StateOwnershipKind[])ownershipKinds.Clone();
        public StateBoundaryFallback Fallback { get; }

        /// <summary>
        /// True when the boundary resolves a split container field by field
        /// rather than treating its whole serialized root as one owner. A
        /// boundary that recurses only into same-owner children declares
        /// false; `BoundaryCatalogTests` requires every true entry to declare
        /// the ContextualSplit ownership kind.
        /// </summary>
        public bool RecursesIntoContextualSplit { get; }

        public string SourceFile { get; }
        public string SiteToken { get; }
        public string FallbackToken { get; }
        public string Description { get; }

        public bool DeclaresSurface(StateOwnershipSurface surface)
        {
            for (int i = 0; i < surfaces.Length; i++)
            {
                if (surfaces[i] == surface)
                    return true;
            }
            return false;
        }

        public bool DeclaresOwnership(StateOwnershipKind ownership)
        {
            for (int i = 0; i < ownershipKinds.Length; i++)
            {
                if (ownershipKinds[i] == ownership)
                    return true;
            }
            return false;
        }
    }

    public sealed class StateBoundaryDiagnostic
    {
        internal StateBoundaryDiagnostic(
            StateBoundaryDiagnosticCode code,
            string boundaryId,
            string message)
        {
            Code = code;
            BoundaryId = boundaryId ?? string.Empty;
            Message = message ?? string.Empty;
        }

        public StateBoundaryDiagnosticCode Code { get; }
        public string BoundaryId { get; }
        public string Message { get; }

        public override string ToString()
        {
            return "[" + Code + "] " + BoundaryId + ": " + Message;
        }
    }

    public sealed class StateBoundaryCoverage
    {
        private readonly StateOwnershipSurface[] surfaces;
        private readonly StateOwnershipKind[] ownershipKinds;
        private readonly int[] kindCounts;

        internal StateBoundaryCoverage(
            int entryCount,
            StateOwnershipSurface[] surfaces,
            StateOwnershipKind[] ownershipKinds,
            int[] kindCounts)
        {
            EntryCount = entryCount;
            this.surfaces = surfaces ?? new StateOwnershipSurface[0];
            this.ownershipKinds = ownershipKinds ??
                                  new StateOwnershipKind[0];
            this.kindCounts = kindCounts ?? new int[0];
        }

        public int EntryCount { get; }
        public StateOwnershipSurface[] Surfaces =>
            (StateOwnershipSurface[])surfaces.Clone();
        public StateOwnershipKind[] OwnershipKinds =>
            (StateOwnershipKind[])ownershipKinds.Clone();

        public bool HasSurface(StateOwnershipSurface surface)
        {
            for (int i = 0; i < surfaces.Length; i++)
            {
                if (surfaces[i] == surface)
                    return true;
            }
            return false;
        }

        public bool HasOwnership(StateOwnershipKind ownership)
        {
            for (int i = 0; i < ownershipKinds.Length; i++)
            {
                if (ownershipKinds[i] == ownership)
                    return true;
            }
            return false;
        }

        public int CountOwnership(StateOwnershipKind ownership)
        {
            for (int i = 0; i < ownershipKinds.Length; i++)
            {
                if (ownershipKinds[i] == ownership)
                    return kindCounts[i];
            }
            return 0;
        }
    }

    /// <summary>
    /// The enumerated inventory of production boundaries and selected policy
    /// helpers for ownership-classified state, including generic vanilla
    /// player-mutation primitives. Helper entries support structural
    /// classification but do not prove live caller coverage. The catalogue is
    /// paired with the <see cref="StateFieldManifest"/> split of mixed payload
    /// fields so declared ownership roles and source anchors can be audited.
    /// </summary>
    public static class StateBoundaryCatalog
    {
        private const int MaxIdLength = 96;
        private const int MaxDiagnosticCount = 512;

        private static readonly object Sync = new object();

        private static readonly StateBoundaryEntry[] Entries =
            CreateEntries();

        private static readonly HashSet<string> ReportedDiagnostics =
            new HashSet<string>(StringComparer.Ordinal);

        private static Action<StateBoundaryDiagnostic> diagnosticSink;

        public static Action<StateBoundaryDiagnostic> DiagnosticSink
        {
            get
            {
                lock (Sync)
                    return diagnosticSink;
            }
            set
            {
                lock (Sync)
                    diagnosticSink = value;
            }
        }

        public static StateBoundaryEntry[] GetEntries()
        {
            var copy = new StateBoundaryEntry[Entries.Length];
            Array.Copy(Entries, copy, Entries.Length);
            return copy;
        }

        public static StateBoundaryEntry[] GetEntries(StateBoundaryKind kind)
        {
            var matches = new List<StateBoundaryEntry>();
            for (int i = 0; i < Entries.Length; i++)
            {
                if (Entries[i].Kind == kind)
                    matches.Add(Entries[i]);
            }
            return matches.ToArray();
        }

        public static bool TryGetEntry(
            string id,
            out StateBoundaryEntry entry)
        {
            entry = null;
            if (string.IsNullOrEmpty(id))
                return false;

            for (int i = 0; i < Entries.Length; i++)
            {
                if (string.Equals(
                        Entries[i].Id,
                        id,
                        StringComparison.Ordinal))
                {
                    entry = Entries[i];
                    return true;
                }
            }

            return false;
        }

        public static StateBoundaryCoverage GetCoverage()
        {
            var surfaces = new List<StateOwnershipSurface>();
            var kinds = new List<StateOwnershipKind>();
            for (int i = 0; i < Entries.Length; i++)
            {
                for (int s = 0; s < Entries[i].Surfaces.Length; s++)
                {
                    if (!surfaces.Contains(Entries[i].Surfaces[s]))
                        surfaces.Add(Entries[i].Surfaces[s]);
                }

                for (int k = 0; k < Entries[i].OwnershipKinds.Length; k++)
                {
                    if (!kinds.Contains(Entries[i].OwnershipKinds[k]))
                        kinds.Add(Entries[i].OwnershipKinds[k]);
                }
            }

            StateOwnershipKind[] kindArray = kinds.ToArray();
            var counts = new int[kindArray.Length];
            for (int i = 0; i < Entries.Length; i++)
            {
                for (int k = 0; k < Entries[i].OwnershipKinds.Length; k++)
                {
                    for (int c = 0; c < kindArray.Length; c++)
                    {
                        if (kindArray[c] == Entries[i].OwnershipKinds[k])
                            counts[c]++;
                    }
                }
            }

            return new StateBoundaryCoverage(
                Entries.Length,
                surfaces.ToArray(),
                kindArray,
                counts);
        }

        /// <summary>
        /// Structural audit of the enumeration: every boundary names its site,
        /// its fallback and an owner that may actually be stored there, every
        /// classifier surface is enumerated by at least one boundary, and the
        /// three boundary families the roadmap names are each present.
        /// </summary>
        public static StateBoundaryDiagnostic[] Validate()
        {
            var diagnostics = new List<StateBoundaryDiagnostic>();
            var seen = new HashSet<string>(StringComparer.Ordinal);

            for (int i = 0; i < Entries.Length; i++)
            {
                StateBoundaryEntry entry = Entries[i];
                if (string.IsNullOrEmpty(entry.Id))
                {
                    diagnostics.Add(
                        Create(
                            StateBoundaryDiagnosticCode.EmptyId,
                            string.Empty,
                            "an enumerated boundary has no id"));
                    continue;
                }

                if (!seen.Add(entry.Id))
                {
                    diagnostics.Add(
                        Create(
                            StateBoundaryDiagnosticCode.DuplicateId,
                            entry.Id,
                            "the boundary id is enumerated more than once"));
                }

                if (string.IsNullOrEmpty(entry.Description))
                {
                    diagnostics.Add(
                        Create(
                            StateBoundaryDiagnosticCode.EmptyDescription,
                            entry.Id,
                            "the boundary has no description"));
                }

                if (entry.Surfaces.Length == 0)
                {
                    diagnostics.Add(
                        Create(
                            StateBoundaryDiagnosticCode.NoSurfaces,
                            entry.Id,
                            "the boundary names no ownership surface"));
                }

                if (entry.OwnershipKinds.Length == 0)
                {
                    diagnostics.Add(
                        Create(
                            StateBoundaryDiagnosticCode.NoOwnershipKinds,
                            entry.Id,
                            "the boundary names no ownership kind"));
                }

                for (int k = 0; k < entry.OwnershipKinds.Length; k++)
                {
                    if (entry.OwnershipKinds[k] ==
                        StateOwnershipKind.Unclassified)
                    {
                        diagnostics.Add(
                            Create(
                                StateBoundaryDiagnosticCode
                                    .UnstorableOwnershipKind,
                                entry.Id,
                                "unclassified state is never a boundary outcome"));
                    }
                    else if (!StateFieldManifest.IsStorableOwnership(
                                 entry.OwnershipKinds[k]))
                    {
                        diagnostics.Add(
                            Create(
                                StateBoundaryDiagnosticCode
                                    .UnstorableOwnershipKind,
                                entry.Id,
                                "the boundary names an ownership kind that cannot be stored"));
                    }
                }

                if (string.IsNullOrEmpty(entry.SourceFile))
                {
                    diagnostics.Add(
                        Create(
                            StateBoundaryDiagnosticCode.EmptySourceFile,
                            entry.Id,
                            "the boundary names no production file"));
                }

                if (string.IsNullOrEmpty(entry.SiteToken))
                {
                    diagnostics.Add(
                        Create(
                            StateBoundaryDiagnosticCode.EmptySiteToken,
                            entry.Id,
                            "the boundary names no production site token"));
                }

                if (string.IsNullOrEmpty(entry.FallbackToken))
                {
                    diagnostics.Add(
                        Create(
                            StateBoundaryDiagnosticCode.EmptyFallbackToken,
                            entry.Id,
                            "the boundary names no fail-closed token"));
                }
            }

            ValidateCoverage(diagnostics);
            return Bound(diagnostics);
        }

        /// <summary>
        /// Proves that every enumerated site and fail-closed token still exists
        /// in the declared production file. The reader returns source text for
        /// a project-relative path or null when the file is unavailable.
        /// </summary>
        public static StateBoundaryDiagnostic[] ValidateSourceEvidence(
            Func<string, string> readSource)
        {
            var diagnostics = new List<StateBoundaryDiagnostic>();
            if (readSource == null)
            {
                diagnostics.Add(
                    Create(
                        StateBoundaryDiagnosticCode.SourceFileMissing,
                        string.Empty,
                        "no source reader was supplied"));
                return diagnostics.ToArray();
            }

            var cache = new Dictionary<string, string>(StringComparer.Ordinal);
            for (int i = 0; i < Entries.Length; i++)
            {
                StateBoundaryEntry entry = Entries[i];
                if (string.IsNullOrEmpty(entry.SourceFile))
                    continue;

                string source;
                if (!cache.TryGetValue(entry.SourceFile, out source))
                {
                    source = readSource(entry.SourceFile);
                    if (source != null)
                        source = source.Replace("\r\n", "\n");
                    cache[entry.SourceFile] = source;
                }

                if (source == null)
                {
                    diagnostics.Add(
                        Create(
                            StateBoundaryDiagnosticCode.SourceFileMissing,
                            entry.Id,
                            "the declared production file '" +
                            Bound(entry.SourceFile) + "' could not be read"));
                    continue;
                }

                if (!string.IsNullOrEmpty(entry.SiteToken) &&
                    !source.Contains(entry.SiteToken))
                {
                    diagnostics.Add(
                        Create(
                            StateBoundaryDiagnosticCode.SiteTokenMissing,
                            entry.Id,
                            "the declared production site token is absent from " +
                            Bound(entry.SourceFile)));
                }

                if (!string.IsNullOrEmpty(entry.FallbackToken) &&
                    !source.Contains(entry.FallbackToken))
                {
                    diagnostics.Add(
                        Create(
                            StateBoundaryDiagnosticCode.FallbackTokenMissing,
                            entry.Id,
                            "the declared fail-closed token is absent from " +
                            Bound(entry.SourceFile)));
                }
            }

            return Bound(diagnostics);
        }

        public static void ReportInvalidBoundariesOnce()
        {
            StateBoundaryDiagnostic[] diagnostics = Validate();
            for (int i = 0; i < diagnostics.Length; i++)
                ReportOnce(diagnostics[i]);
        }

        public static string DescribeBoundaries()
        {
            var builder = new StringBuilder();
            builder.Append("boundaries=").Append(Entries.Length);
            StateBoundaryKind[] kinds =
            {
                StateBoundaryKind.NetworkEgress,
                StateBoundaryKind.NetworkIngress,
                StateBoundaryKind.PersistenceWrite,
                StateBoundaryKind.PersistenceRead,
                StateBoundaryKind.GenericMutationPrimitive,
                StateBoundaryKind.GenericReadPrimitive,
                StateBoundaryKind.AuthorityAdmission
            };
            for (int i = 0; i < kinds.Length; i++)
            {
                int count = 0;
                for (int e = 0; e < Entries.Length; e++)
                {
                    if (Entries[e].Kind == kinds[i])
                        count++;
                }
                builder.Append(' ')
                    .Append(ShortName(kinds[i]))
                    .Append('=')
                    .Append(count);
            }
            return builder.ToString();
        }

        public static void ResetDiagnosticHistory()
        {
            lock (Sync)
                ReportedDiagnostics.Clear();
        }

        private static void ValidateCoverage(
            List<StateBoundaryDiagnostic> diagnostics)
        {
            StateBoundaryCoverage coverage = GetCoverage();
            // Enumerated from the surface enum rather than a hand-maintained
            // subset: the previous list silently omitted
            // PlayerGameResOverlayComposition, so a declared mixed-scalar
            // policy could exist with no catalogued boundary at all.
            foreach (StateOwnershipSurface surface in
                     Enum.GetValues(typeof(StateOwnershipSurface)))
            {
                if (!coverage.HasSurface(surface))
                {
                    diagnostics.Add(
                        Create(
                            StateBoundaryDiagnosticCode.SurfaceNotEnumerated,
                            string.Empty,
                            "no boundary enumerates the " + surface +
                            " surface"));
                }
            }

            // The storable ownership kinds are the enum minus Unclassified,
            // which no boundary may declare as an outcome.
            foreach (StateOwnershipKind kind in
                     Enum.GetValues(typeof(StateOwnershipKind)))
            {
                if (kind == StateOwnershipKind.Unclassified ||
                    coverage.HasOwnership(kind))
                {
                    continue;
                }

                diagnostics.Add(
                    Create(
                        StateBoundaryDiagnosticCode.OwnershipKindNotEnumerated,
                        string.Empty,
                        "no boundary consumes " + kind + " state"));
            }

            RequireKind(
                diagnostics,
                StateBoundaryKind.GenericMutationPrimitive,
                StateBoundaryDiagnosticCode.NoMutationPrimitiveEnumerated);
            RequireKind(
                diagnostics,
                StateBoundaryKind.PersistenceWrite,
                StateBoundaryDiagnosticCode.NoPersistenceBoundaryEnumerated);
            RequireKind(
                diagnostics,
                StateBoundaryKind.PersistenceRead,
                StateBoundaryDiagnosticCode.NoPersistenceBoundaryEnumerated);
            RequireKind(
                diagnostics,
                StateBoundaryKind.NetworkEgress,
                StateBoundaryDiagnosticCode.NoNetworkBoundaryEnumerated);
            RequireKind(
                diagnostics,
                StateBoundaryKind.NetworkIngress,
                StateBoundaryDiagnosticCode.NoNetworkBoundaryEnumerated);
        }

        private static void RequireKind(
            List<StateBoundaryDiagnostic> diagnostics,
            StateBoundaryKind kind,
            StateBoundaryDiagnosticCode code)
        {
            for (int i = 0; i < Entries.Length; i++)
            {
                if (Entries[i].Kind == kind)
                    return;
            }

            diagnostics.Add(
                Create(
                    code,
                    string.Empty,
                    "the enumeration contains no " + kind + " boundary"));
        }

        private static StateBoundaryDiagnostic Create(
            StateBoundaryDiagnosticCode code,
            string boundaryId,
            string message)
        {
            return new StateBoundaryDiagnostic(
                code,
                Bound(boundaryId),
                message);
        }

        private static StateBoundaryDiagnostic[] Bound(
            List<StateBoundaryDiagnostic> diagnostics)
        {
            if (diagnostics.Count <= MaxDiagnosticCount)
                return diagnostics.ToArray();

            var bounded = new StateBoundaryDiagnostic[MaxDiagnosticCount];
            for (int i = 0; i < MaxDiagnosticCount; i++)
                bounded[i] = diagnostics[i];
            return bounded;
        }

        private static void ReportOnce(StateBoundaryDiagnostic diagnostic)
        {
            if (diagnostic == null)
                return;

            string key = diagnostic.Code + ":" + diagnostic.BoundaryId;
            Action<StateBoundaryDiagnostic> sink;
            lock (Sync)
            {
                if (!ReportedDiagnostics.Add(key))
                    return;
                sink = diagnosticSink;
            }

            if (sink == null)
                return;

            try
            {
                sink(diagnostic);
            }
            catch
            {
                // A reporting sink must never turn an audit into an exception.
            }
        }

        private static string Bound(string value)
        {
            if (string.IsNullOrEmpty(value))
                return string.Empty;
            return value.Length <= MaxIdLength
                ? value
                : value.Substring(0, MaxIdLength);
        }

        private static string ShortName(StateBoundaryKind kind)
        {
            switch (kind)
            {
                case StateBoundaryKind.NetworkEgress:
                    return "egress";
                case StateBoundaryKind.NetworkIngress:
                    return "ingress";
                case StateBoundaryKind.PersistenceWrite:
                    return "persist_write";
                case StateBoundaryKind.PersistenceRead:
                    return "persist_read";
                case StateBoundaryKind.GenericMutationPrimitive:
                    return "mutation_primitive";
                case StateBoundaryKind.GenericReadPrimitive:
                    return "read_primitive";
                default:
                    return "authority";
            }
        }

        private static StateBoundaryEntry[] CreateEntries()
        {
            var entries = new List<StateBoundaryEntry>();

            Add(entries, "native.campaign-save.field-coverage",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.CampaignSaveField },
                new[] { StateOwnershipKind.Campaign, StateOwnershipKind.Character },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Patches/Saves/CampaignSaveManifestPatches.cs",
                siteToken: "CanUseSave(", fallbackToken: "unclassified native save fields",
                description: "Online native capture, codec and installation refuse an uncovered GameSave type before slot or world mutation; standalone saves remain vanilla.");

            Add(entries, "native.campaign-save.full-graph-player-game-res",
                StateBoundaryKind.PersistenceRead,
                new[] { StateOwnershipSurface.CampaignSaveField,
                    StateOwnershipSurface.PlayerGameResParameter,
                    StateOwnershipSurface.ItemField },
                new[] { StateOwnershipKind.Campaign, StateOwnershipKind.Character,
                    StateOwnershipKind.SessionRuntime, StateOwnershipKind.LocalConfiguration,
                    StateOwnershipKind.Derived, StateOwnershipKind.ContextualSplit },
                StateBoundaryFallback.RejectAndReport, recurses: true,
                file: "Multiplayer/Ownership/NativeFullSaveGraphBoundary.cs",
                siteToken: "private static bool TryValidatePlayerGameRes(GameRes value, out string error)",
                fallbackToken: "!StateOwnershipPolicy.TryClassifyPlayerGameResParameter(canonical, out _)",
                description: "Online native save admission recursively validates the mixed player inventory's six GameRes members and classifies every canonical root resource key; unsupported ownership, item atoms or nested native shapes reject the whole save before decode handoff.");

            Add(entries, "persistence.save-transfer.field-coverage",
                StateBoundaryKind.PersistenceRead,
                new[] { StateOwnershipSurface.CampaignSaveField },
                new[] { StateOwnershipKind.Campaign, StateOwnershipKind.Character },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Session/SaveTransferManager.cs",
                siteToken: "EnsureSaveFieldCoverage(",
                fallbackToken: "native campaign save fields are not fully classified",
                description: "Transfer send/cache/write/load boundaries stop before an uncovered native root can be persisted or dispatched for installation.");

            Add(entries, "native.tech-snapshot.save-field-coverage",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.CampaignSaveField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Progression/TechSnapshotState.cs",
                siteToken: "CampaignSaveFieldBoundary.EnsureCoverage(candidate)",
                fallbackToken: "campaign save fields are not fully classified",
                description: "Technology snapshots check the actual save source and replacement target before swapping shared progression lists.");

            Add(entries, "persistence.character-record.native-field-coverage",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.CampaignSaveField, StateOwnershipSurface.PlayerRootField,
                        StateOwnershipSurface.PlayerGameResParameter, StateOwnershipSurface.ItemField },
                new[] { StateOwnershipKind.Campaign, StateOwnershipKind.Character, StateOwnershipKind.ContextualSplit },
                StateBoundaryFallback.RejectAndReport, recurses: true,
                file: "Multiplayer/Players/JoinerProfileManager.NativeBootstrapCapture.cs",
                siteToken: "EnsurePlayerRootManifestCoverage(data, save)",
                fallbackToken: "if (!EnsureRecordManifestCoverage())",
                description: "Profile capture, file codec and install require the compiled profile, native save, Item and GameRes manifests before changing character state.");

            Add(entries, "persistence.character-record.capture-admission",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.PlayerRootField, StateOwnershipSurface.PlayerGameResParameter,
                        StateOwnershipSurface.ItemField },
                new[] { StateOwnershipKind.Character },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Characters/CharacterProfileCaptureBoundary.cs",
                siteToken: "TryCapture(SteamIdCharacterHandle handle,",
                fallbackToken: "return Current() && capture(item, save, Current) && Current();",
                description: "Live character capture pins the local actor, admission, commit attempt, game, save, Item and parameter bag. Its non-escaping continuing guard is consumed between native capture phases and item/effect roots; refusal stops later work and candidate acceptance. This is not rollback of an already executed native callback or an atomic campaign checkpoint.");

            Add(entries, "persistence.character-record.install-admission",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.PlayerRootField, StateOwnershipSurface.PlayerGameResParameter,
                        StateOwnershipSurface.ItemField },
                new[] { StateOwnershipKind.Character },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Characters/CharacterProfileInstallContext.cs",
                siteToken: "internal bool TryEnter(Item target, GameSave targetSave,",
                fallbackToken: "The character install target has been replaced.",
                description: "Pre-spawn installation enters the captured actor scope only while the exact preparation, admission, save, Item and GameRes remain current; later mutation checks use the same context, not a durable Steam ID alone.");

            Add(entries, "persistence.character-record.restore-attempt",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.PlayerRootField, StateOwnershipSurface.PlayerGameResParameter,
                        StateOwnershipSurface.ItemField },
                new[] { StateOwnershipKind.Character, StateOwnershipKind.Derived,
                        StateOwnershipKind.SessionRuntime, StateOwnershipKind.LocalConfiguration },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Players/JoinerProfileManager.Restore.cs",
                siteToken: "private bool IsPreparedInstallTargetCurrent(",
                fallbackToken: "The prepared character load was replaced.",
                description: "The restore attempt pins its preparation, record, admission and native target through personal restore, transfer-reset, appearance and completion bookkeeping. Superseded callbacks stop later work; already completed native effects are not rolled back by this identity gate.");

            Add(entries, "network.player-parity.native-field-coverage",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.PlayerRootField, StateOwnershipSurface.PlayerGameResParameter },
                new[] { StateOwnershipKind.Campaign, StateOwnershipKind.Character, StateOwnershipKind.ContextualSplit, StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: true,
                file: "Multiplayer/Players/PlayerParitySync.cs",
                siteToken: "RequireMixedPayloadCoverage();",
                fallbackToken: "Player parity or GameRes field manifest does not cover the record",
                description: "Parity capture, codecs and application check actual compiled fields, including recovery sends and incoming snapshots, not publication alone.");

            Add(entries, "network.player-gameres.exact-codec",
                StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.PlayerGameResParameter },
                new[] { StateOwnershipKind.Campaign, StateOwnershipKind.Character, StateOwnershipKind.ContextualSplit },
                StateBoundaryFallback.RejectAndReport, recurses: true,
                file: "Multiplayer/Ownership/PlayerGameResJsonBoundary.cs",
                siteToken: "TryDeserialize(",
                fallbackToken: "player GameRes JSON contains an unknown, duplicate or invalid field",
                description: "The mixed bag's six exact fields, finite values and bounded aligned vectors are admitted before constructing a detached GameRes; projection still decides atom ownership.");

            Add(entries, "native.item.field-coverage",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.ItemField, StateOwnershipSurface.PlayerGameResParameter },
                new[] { StateOwnershipKind.Campaign, StateOwnershipKind.Character, StateOwnershipKind.SessionRuntime, StateOwnershipKind.ContextualSplit },
                StateBoundaryFallback.RejectAndReport, recurses: true,
                file: "Multiplayer/Ownership/NativeItemStateBoundary.cs",
                siteToken: "TryValidateForInstall(",
                fallbackToken: "native item or nested GameRes fields are unclassified",
                description: "Native item capture, bounded decoding and projection construction require actual backing-type coverage, including each nested child/bag before serialization callbacks or installation.");

            Add(
                entries,
                "network.player-parity.egress",
                StateBoundaryKind.NetworkEgress,
                new[]
                {
                    StateOwnershipSurface.PlayerRootField,
                    StateOwnershipSurface.PlayerGameResParameter
                },
                new[]
                {
                    StateOwnershipKind.Campaign,
                    StateOwnershipKind.SessionRuntime,
                    StateOwnershipKind.ContextualSplit,
                },
                StateBoundaryFallback.RetainCurrentAndReport,
                recurses: true,
                file: "Multiplayer/Players/PlayerParitySync.cs",
                siteToken: "SerializeSnapshot(snapshot)",
                fallbackToken: "StateFieldManifest.IsValidForPublication(",
                description:
                    "The per-player parity snapshot publishes campaign and " +
                    "presentation state. A snapshot is withheld when the mixed " +
                    "payload manifest has no owner for one of its fields.");

            Add(
                entries,
                "network.player-parity.ingress",
                StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.PlayerGameResParameter },
                new[] { StateOwnershipKind.Campaign, StateOwnershipKind.ContextualSplit },
                StateBoundaryFallback.RejectAndReport,
                recurses: true,
                file: "Multiplayer/Players/PlayerParitySync.cs",
                siteToken: "ProjectPlayerGameResCampaignValues(",
                fallbackToken: "throw new InvalidDataException",
                description:
                    "A received parity payload is fully consumed and its " +
                    "campaign keys are projected before any merge decision. " +
                    "Structural faults reject the packet.");

            Add(
                entries,
                "network.player-parity-baseline.capture",
                StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.PlayerGameResParameter },
                new[] { StateOwnershipKind.Campaign, StateOwnershipKind.ContextualSplit },
                StateBoundaryFallback.RetainCurrentAndReport,
                recurses: true,
                file: "Multiplayer/Players/PlayerParitySync.Baselines.cs",
                siteToken: "internal bool TryCaptureReceiverBaseline(",
                fallbackToken: "PlayerCampaignBaselineCodec.TryCreate(",
                description:
                    "A targeted receiver offer captures the complete classified campaign GameRes projection under the current host session, native roots and shared parity sequence; personal and presentation state stays outside the baseline.");

            Add(
                entries,
                "network.player-parity-baseline.decode",
                StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.PlayerGameResParameter },
                new[] { StateOwnershipKind.Campaign, StateOwnershipKind.ContextualSplit },
                StateBoundaryFallback.RejectAndReport,
                recurses: true,
                file: "Multiplayer/Players/PlayerCampaignBaselineCodec.cs",
                siteToken: "public static bool TryDecode(byte[] payload, out PlayerCampaignBaselineSnapshot snapshot)",
                fallbackToken: "if (!EnsurePayloadCoverage() || payload == null || payload.Length < HeaderBytes ||",
                description:
                    "The dedicated readiness codec bounds its frame and validates exact strict-UTF8 canonical campaign keys, value domains, duplicates, aliases and trailing bytes before constructing an immutable projection.");

            Add(
                entries,
                "authority.player-parity-baseline.install",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.PlayerGameResParameter },
                new[] { StateOwnershipKind.Campaign, StateOwnershipKind.ContextualSplit },
                StateBoundaryFallback.RetainCurrentAndReport,
                recurses: true,
                file: "Multiplayer/Players/PlayerParitySync.Baselines.cs",
                siteToken: "internal PlayerCampaignBaselineApplyResult TryApplyReceiverBaseline(",
                fallbackToken: "PlayerCampaignBaselineApply.TryApply(",
                description:
                    "Only the authenticated current host and exact ready client target can install campaign parameters. Pending local offers defer; native writes require full projection readback and a final passive root fence before the private receipt commits.");

            Add(
                entries,
                "authority.player-parity.campaign-merge",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.PlayerGameResParameter },
                new[] { StateOwnershipKind.Campaign, StateOwnershipKind.ContextualSplit },
                StateBoundaryFallback.RetainCurrentAndReport,
                recurses: true,
                file: "Multiplayer/Players/PlayerParitySync.cs",
                siteToken: "DecidePlayerGameResMerge(",
                fallbackToken: "decision != StateMergeDecision.ApplyIncoming",
                description:
                    "The merge rule decides whether a peer campaign mutation " +
                    "applies. Peer and unrevisioned inputs keep an unclassified " +
                    "or host-simulation key's current value; only the " +
                    "authenticated host checkpoint may install a host-simulation " +
                    "value on a client.");

            Add(
                entries,
                "authority.player-parity.pending-rebase",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.PlayerGameResParameter },
                new[] { StateOwnershipKind.Campaign, StateOwnershipKind.ContextualSplit },
                StateBoundaryFallback.RetainCurrentAndReport,
                recurses: true,
                file: "Multiplayer/Players/PlayerParitySync.cs",
                siteToken: "DecidePlayerGameResPendingRebase(",
                fallbackToken: "StateRebaseDecision.Reject",
                description:
                    "A client mutation made before the first host baseline is " +
                    "rebased only when its key is a classified campaign key " +
                    "with an allowed value.");

            Add(
                entries,
                "authority.morgue-count.manual-repair",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.PlayerGameResParameter },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport,
                recurses: false,
                file: "Multiplayer/Chat/DebugCommands/MorgueCountRepairCommand.cs",
                siteToken: "ClassifyPlayerGameResParameter(",
                fallbackToken: "rule.Ownership != StateOwnershipKind.Campaign ||",
                description:
                    "The explicit host-only morgue recovery validates the " +
                    "cur_bodies_count campaign key against campaign ownership, " +
                    "the exact integer domain and GameRes coverage before " +
                    "capturing or applying the count; it never scans corpses.");

            Add(
                entries,
                "authority.replay.personal-key-guard",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.PlayerGameResParameter },
                new[] { StateOwnershipKind.Campaign,
                        StateOwnershipKind.SessionRuntime,
                        StateOwnershipKind.Derived },
                StateBoundaryFallback.RejectAndReport,
                recurses: false,
                file: "Patches/Online/Progression/ObserverReplayFlowPatches.cs",
                siteToken: "ClassifyPlayerGameResParameter(",
                fallbackToken: "return ObserverParamKeyClass.Unclassified;",
                description:
                    "Inside a marked replay of another player's graph (note FD), " +
                    "the observer's own personal key is skipped. Campaign, " +
                    "session-runtime and derived keys pass; an unclassified or " +
                    "other key fails closed, and a failed classification is " +
                    "unclassified.");

            Add(
                entries,
                "authority.game-res-bag.scalar-ownership",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.PlayerGameResParameter },
                new[] { StateOwnershipKind.Campaign,
                        StateOwnershipKind.Character },
                StateBoundaryFallback.RejectAndReport,
                recurses: false,
                file: "Multiplayer/Ownership/StateFieldManifest.GameRes.cs",
                siteToken: "ScalarOwnership(",
                fallbackToken: "TryClassifyPlayerGameResParameter(",
                description:
                    "The bag's four dedicated scalars take their owner from " +
                    "the key policy. An unclassified scalar keeps no lane and " +
                    "fails the payload's structural audit, which refuses the " +
                    "GameRes boundary rather than guessing an owner.");

            Add(
                entries,
                "authority.legacy-save.ownership-map",
                StateBoundaryKind.AuthorityAdmission,
                new[]
                {
                    StateOwnershipSurface.CampaignSaveField,
                    StateOwnershipSurface.PlayerGameResParameter
                },
                new[]
                {
                    StateOwnershipKind.Campaign,
                    StateOwnershipKind.Character,
                    StateOwnershipKind.SessionRuntime,
                    StateOwnershipKind.LocalConfiguration,
                    StateOwnershipKind.Derived,
                    StateOwnershipKind.ContextualSplit
                },
                StateBoundaryFallback.RejectAndReport,
                recurses: false,
                file: "Multiplayer/Ownership/LegacySaveOwnershipMap.cs",
                siteToken: "TryClassifyMember(",
                fallbackToken: "LegacySaveOwnershipRefusal.UnclassifiedMember",
                description:
                    "The read-only ownership map classifies every decoded " +
                    "legacy root member through the same 46-row table as the " +
                    "GKNW witness, and classifies every player-bag key through " +
                    "the ownership policy. An unclassified or ambiguous member " +
                    "or key refuses the whole map; nothing is installed or " +
                    "written.");

            Add(
                entries,
                "authority.player-parity.field-manifest",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.PlayerRootField },
                new[]
                {
                    StateOwnershipKind.Campaign,
                    StateOwnershipKind.Character,
                    StateOwnershipKind.SessionRuntime,
                    StateOwnershipKind.Derived,
                    StateOwnershipKind.ContextualSplit
                },
                StateBoundaryFallback.RetainCurrentAndReport,
                recurses: true,
                file: "Multiplayer/Ownership/StateFieldManifest.cs",
                siteToken: "TryClassifyPlayerRootField(",
                fallbackToken: "IsValidForPublication(",
                description:
                    "Every mixed payload field resolves its ownership against " +
                    "the player-root policy table. A payload with an " +
                    "unresolved or mismatched anchor is never publishable.");

            Add(
                entries,
                "persistence.character-record.capture",
                StateBoundaryKind.PersistenceWrite,
                new[]
                {
                    StateOwnershipSurface.PlayerGameResParameter,
                    StateOwnershipSurface.ItemField
                },
                new[] { StateOwnershipKind.Character, StateOwnershipKind.ContextualSplit },
                StateBoundaryFallback.RejectAndReport,
                recurses: true,
                file: "Multiplayer/Players/PersonalCharacterParameters.cs",
                siteToken: "GetKnownPersonalPlayerGameResParameterKeys()",
                fallbackToken: "conflicting aliases",
                description:
                    "Only character-owned keys become the Steam-ID record's " +
                    "explicit parameters; a conflicting alias fails the record.");

            Add(
                entries,
                "persistence.character-record.read",
                StateBoundaryKind.PersistenceRead,
                new[] { StateOwnershipSurface.PlayerGameResParameter },
                new[] { StateOwnershipKind.Character, StateOwnershipKind.ContextualSplit },
                StateBoundaryFallback.RejectAndReport,
                recurses: true,
                file: "Multiplayer/Players/PersonalCharacterParameters.cs",
                siteToken: "internal static List<PersonalCharacterParameter> Read(",
                fallbackToken: "invalid character parameter count",
                description:
                    "A stored character record is decoded into explicit " +
                    "parameter snapshots and installed only after a verified " +
                    "pre-spawn target is resolved.");

            Add(
                entries,
                "persistence.character-record.transfer-reset",
                StateBoundaryKind.PersistenceWrite,
                new[] { StateOwnershipSurface.PlayerGameResParameter },
                new[] { StateOwnershipKind.Derived,
                        StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RecomputeAndReport,
                recurses: false,
                file: "Multiplayer/Players/JoinerProfileManager.Restore.cs",
                siteToken: "PlayerGameResTransferReset.Apply(",
                fallbackToken:
                    "The personal character record failed validation during install.",
                description:
                    "Derived scratch and local presentation latches inherited " +
                    "from a downloaded host save are cleared before spawn " +
                    "instead of being copied into the character record.");

            Add(
                entries,
                "persistence.character-record.coverage",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.PlayerGameResParameter },
                new[] { StateOwnershipKind.Character },
                StateBoundaryFallback.RejectAndReport,
                recurses: false,
                file: "Multiplayer/Persistence/CharacterPersistenceCoverage.cs",
                siteToken: "ClassifyPlayerGameResParameter(name)",
                fallbackToken:
                    "character-owned value has no declared persistence",
                description:
                    "Every character-owned root field and GameRes parameter " +
                    "the policy declares must name exactly one persistence " +
                    "mechanism, and every claim must name a value the policy " +
                    "really owns, so a newly character-owned field cannot be " +
                    "dropped from the record.");

            Add(
                entries,
                "persistence.character-record.retained-custody",
                StateBoundaryKind.PersistenceRead,
                new[] { StateOwnershipSurface.PlayerRootField,
                        StateOwnershipSurface.PlayerGameResParameter,
                        StateOwnershipSurface.ItemField },
                new[] { StateOwnershipKind.Character },
                StateBoundaryFallback.RejectAndReport,
                recurses: false,
                file: "Multiplayer/Persistence/RetainedCharacterRecords.cs",
                siteToken: "CharacterRecordCarryForward.Decide(",
                fallbackToken: "CharacterRecordDecision.UnknownCharacter",
                description:
                    "The host holds one exact record reference per enrolled " +
                    "Steam-ID character across complete checkpoints, carried " +
                    "forward verbatim for an absent character and advanced only by a " +
                    "freshly prepared record for an active one. A returning " +
                    "character's record is judged against that retained copy, and a " +
                    "character the campaign never enrolled is refused instead of " +
                    "being given a fabricated record; grant obligations are " +
                    "deliberately not part of it.");

            Add(
                entries,
                "persistence.character-record.identity-admission",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.PlayerRootField,
                        StateOwnershipSurface.PlayerGameResParameter,
                        StateOwnershipSurface.ItemField },
                new[] { StateOwnershipKind.Character },
                StateBoundaryFallback.RejectAndReport,
                recurses: false,
                file: "Multiplayer/Players/JoinerProfileManager.cs",
                siteToken: "!profile.IsBoundToCharacter(characterHandle)",
                fallbackToken:
                    "The saved character record belongs to a different ",
                description:
                    "A record whose own identity claim names another Steam-ID " +
                    "character is refused before entry and again before the " +
                    "pre-spawn install, and a capture without a resolved " +
                    "character cannot be written, so the Steam-ID-scoped file " +
                    "name is corroborated by the bytes it contains.");

            Add(
                entries,
                "network.opcode.ownership-admission",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.PlayerGameResParameter },
                new[] { StateOwnershipKind.Campaign,
                        StateOwnershipKind.Character,
                        StateOwnershipKind.ContextualSplit,
                        StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport,
                recurses: false,
                file: "Network/Protocol/ApplicationAdmissionGate.cs",
                siteToken: "OpcodeOwnershipPolicy.IsClassified(op)",
                fallbackToken:
                    "no declared ownership or authority",
                description:
                    "Every dispatched application opcode declares which owner " +
                    "its state belongs to and which authority may apply it, " +
                    "checked by the application admission gate that the single " +
                    "dispatch funnel calls before any handler parses the payload; " +
                    "an opcode that gained a direction but no ownership " +
                    "declaration is dropped instead of handled with an " +
                    "unwritten rule.");

            Add(
                entries,
                "network.opcode.authority-reachability",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.PlayerGameResParameter },
                new[] { StateOwnershipKind.Campaign,
                        StateOwnershipKind.Character,
                        StateOwnershipKind.ContextualSplit,
                        StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport,
                recurses: false,
                file: "Network/Protocol/ApplicationAdmissionGate.cs",
                siteToken: "OpcodeOwnershipPolicy.IsReachable(op)",
                fallbackToken:
                    "cannot exercise its declared ownership",
                description:
                    "A declared authority must be one the declared direction can " +
                    "exercise: the host must be able to send a host-canonical " +
                    "lane and a member must be able to send a sender-authored or " +
                    "request lane. A contradiction between the two policy tables " +
                    "is refused by the same admission gate in the dispatch funnel " +
                    "rather than dispatched with an authority the direction forbids.");

            Add(
                entries,
                "persistence.local-config.write",
                StateBoundaryKind.PersistenceWrite,
                new[] { StateOwnershipSurface.PlayerGameResParameter },
                new[] { StateOwnershipKind.LocalConfiguration },
                StateBoundaryFallback.IgnoreAndReport,
                recurses: false,
                file: "Multiplayer/Players/LocalConfigurationGameResStore.cs",
                siteToken: "ClassifyPlayerGameResParameter(canonical)",
                fallbackToken: "StoreLoadState.Corrupt",
                description:
                    "A direct player GameRes mutation is captured into the " +
                    "account-local store only when the key is classified as " +
                    "local configuration.");

            Add(
                entries,
                "persistence.local-config.read",
                StateBoundaryKind.PersistenceRead,
                new[] { StateOwnershipSurface.PlayerGameResParameter },
                new[] { StateOwnershipKind.LocalConfiguration },
                StateBoundaryFallback.RejectAndReport,
                recurses: false,
                file: "Multiplayer/Players/LocalConfigurationGameResStore.cs",
                siteToken: "string key = StateOwnershipPolicy\n                        .CanonicalizePlayerGameResParameterKey(rawKey);\n                    float value = reader.ReadSingle();\n                    ValidateValue(key, value);",
                fallbackToken: "ClassifyPlayerGameResParameter(key)\n                    .Ownership != StateOwnershipKind.LocalConfiguration ||\n                float.IsNaN(value) || float.IsInfinity(value)",
                description:
                    "A stored local-configuration record is admitted only for " +
                    "classified keys with valid values; corrupt records fail " +
                    "closed rather than erasing a preference.");

            Add(
                entries,
                "persistence.personal-buff.atoms",
                StateBoundaryKind.PersistenceWrite,
                new[] { StateOwnershipSurface.BuffDefinitionResourceAtom },
                new[] { StateOwnershipKind.Character,
                        StateOwnershipKind.ContextualSplit },
                StateBoundaryFallback.RejectAndReport,
                recurses: true,
                file: "Multiplayer/Players/PersonalBuffState.cs",
                siteToken: "ClassifyPlayerGameResParameter(\"body_max\")",
                fallbackToken: "IsConditionDerivedRuntimeBuff(",
                description:
                    "Buff-derived resource atoms are persisted only for the " +
                    "audited definitions; mixed scalars keep their non-buff " +
                    "residual and condition-derived effects are recomputed.");

            Add(
                entries,
                "ownership.item-parameter.atoms",
                StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.ItemField },
                new[] { StateOwnershipKind.Campaign,
                        StateOwnershipKind.Character,
                        StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport,
                recurses: false,
                file: "Multiplayer/Ownership/ItemParameterAtomPolicy.cs",
                siteToken: "if (!TryClassifyAtom(context, key, out rule, out failure))",
                fallbackToken: "item parameter has no owner in this context",
                description:
                    "Decoded item parameter atoms use item-specific evidence, " +
                    "not player-root key ownership or domains. Known atoms " +
                    "follow their campaign or character container; invalid " +
                    "values and session-projection atoms refuse the bag. " +
                    "Unknown native atoms are reported and structurally " +
                    "accepted without acquiring an owner or install authority; " +
                    "the reject fallback describes invalid bags, not those " +
                    "compatibility atoms.");

            Add(
                entries,
                "network.item.bounded-decode",
                StateBoundaryKind.NetworkIngress,
                new[]
                {
                    StateOwnershipSurface.ItemField,
                    StateOwnershipSurface.PlayerGameResParameter
                },
                new[] { StateOwnershipKind.Campaign,
                        StateOwnershipKind.Character },
                StateBoundaryFallback.RejectAndReport,
                recurses: false,
                file: "Multiplayer/Ownership/ItemJsonStateValidation.cs",
                siteToken: "TryClassifyExactItemField(",
                fallbackToken: "item JSON contains an unclassified root field",
                description:
                    "A serialized item root is decoded only after every " +
                    "consumed field resolves to an exact spelling and an " +
                    "explicit campaign or character context.");

            Add(
                entries,
                "network.remote-carry-visual.projection",
                StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.ItemField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport,
                recurses: false,
                file: "Network/Session/OnlineCoopManager.CarryVisual.cs",
                siteToken: "ItemOwnershipContext.SessionActorProjection",
                fallbackToken:
                    "remote carried-item projection policy is unavailable",
                description:
                    "A remote actor's carried item is copied into a reduced " +
                    "session projection. It never becomes a logical carried " +
                    "slot, drop, trade, inventory item or persistence source.");

            Add(
                entries,
                "network.inventory.personal-checkpoint.egress",
                StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.ItemField },
                new[] { StateOwnershipKind.Character },
                StateBoundaryFallback.IgnoreAndReport,
                recurses: false,
                file: "Multiplayer/Gameplay/InventorySync.OperationV3PersonalContinuations.cs",
                siteToken: "private void TrySendPersonalInventoryCheckpoint(",
                fallbackToken: "personalInventoryCheckpointRetryExhausted",
                description:
                    "A client publishes its personal inventory checkpoint as " +
                    "a sender-keyed validation shadow; an oversized or " +
                    "exhausted checkpoint is simply not sent.");

            Add(
                entries,
                "network.inventory.personal-checkpoint.ingress",
                StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.ItemField },
                new[] { StateOwnershipKind.Character },
                StateBoundaryFallback.RejectAndReport,
                recurses: false,
                file: "Multiplayer/Gameplay/InventorySync.OperationV3PersonalHandlers.cs",
                siteToken: "private void HandlePersonalInventoryCheckpoint(",
                fallbackToken: "Rejected personal inventory checkpoint",
                description:
                    "The host accepts a personal inventory checkpoint only " +
                    "from the exact admitted character; it is validated and " +
                    "never installed as campaign or host-character state.");

            Add(
                entries,
                "authority.story-catalog.campaign-key-registration",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.PlayerGameResParameter },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport,
                recurses: false,
                file: "Multiplayer/Progression/StoryCatalogRuntime.cs",
                siteToken: "RegisterCataloguedCampaignAndPersonalGrantReceiptParameters(",
                fallbackToken: "CanRegisterCataloguedCampaignParameterKey(",
                description:
                    "Only schema-validated story-catalog declarations may " +
                    "register a shared campaign key and value domain.");

            Add(
                entries,
                "authority.story-catalog.personal-grant-receipt-registration",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.PlayerGameResParameter },
                new[] { StateOwnershipKind.Character },
                StateBoundaryFallback.RejectAndReport,
                recurses: false,
                file: "Multiplayer/Ownership/StateOwnershipPolicy.cs",
                siteToken: "RegisterCataloguedCampaignAndPersonalGrantReceiptParameters(",
                fallbackToken: "ValidateCataloguedPersonalGrantReceiptParameterKey(",
                description:
                    "Only the exact bounded receipt IDs validated from the " +
                    "story catalog are registered as personal character " +
                    "booleans; campaign and reserved-owner collisions reject " +
                    "the entire registration batch.");

            Add(
                entries,
                "authority.quest.native-reward-transition",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.PlayerGameResParameter },
                new[] { StateOwnershipKind.Character,
                        StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport,
                recurses: false,
                file: "Multiplayer/Progression/NativeQuestRewardTransitions.cs",
                siteToken: "internal static bool TryApplyReward(",
                fallbackToken: "if (!frame.Captured || !IsCurrent(frame))",
                description:
                    "The native one-time quest reward producer rechecks the " +
                    "captured game, save, quest, actor and character " +
                    "continuation after callback-capable account reads before " +
                    "AddToParams; the generic wrapper still classifies each " +
                    "key and the durable grant ledger is not integrated.");

            Add(
                entries,
                "authority.quest.personal-reward",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.PlayerGameResParameter },
                new[] { StateOwnershipKind.Character,
                        StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport,
                recurses: false,
                file: "Multiplayer/Progression/QuestSideEffectSync.cs",
                siteToken: "IsValidPlayerGameResCampaignValue(",
                fallbackToken: "IsPersonalGrantReceipt(",
                description:
                    "Legacy quest side effects distinguish personal receipt " +
                    "keys from domain-validated campaign effects. The durable " +
                    "grant ledger is not yet integrated into this producer.");

            Add(
                entries,
                "authority.checkpoint.native-capture",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.PlayerRootField,
                        StateOwnershipSurface.PlayerGameResParameter },
                new[] { StateOwnershipKind.Campaign,
                        StateOwnershipKind.Character },
                StateBoundaryFallback.RejectAndReport,
                recurses: false,
                file: "Multiplayer/Persistence/CheckpointNativeCapture.cs",
                siteToken: "internal static bool TryCaptureHost(",
                fallbackToken: "Only the local host actor can capture a native checkpoint.",
                description:
                    "Native checkpoint bytes are captured only for the exact " +
                    "admitted local host session and live actor roots; capture " +
                    "alone does not publish a checkpoint or install personal state.");

            Add(
                entries,
                "persistence.campaign.checkpoint-stage",
                StateBoundaryKind.PersistenceWrite,
                new[] { StateOwnershipSurface.PlayerGameResParameter },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport,
                recurses: false,
                file: "Multiplayer/Persistence/CheckpointStagingStore.cs",
                siteToken: "CheckpointManifestCodec.TryEncode",
                fallbackToken: "CheckpointStagingFailure.InvalidManifest",
                description:
                    "A campaign checkpoint is staged as an immutable candidate " +
                    "and published only after its manifest and components " +
                    "verify.");

            Add(
                entries,
                "persistence.checkpoint.publication",
                StateBoundaryKind.PersistenceWrite,
                new[] { StateOwnershipSurface.PlayerGameResParameter },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport,
                recurses: false,
                file: "Multiplayer/Persistence/CheckpointPublication.cs",
                siteToken: "public static bool TryPublish(string root, CheckpointStagedCandidate candidate,",
                fallbackToken: "CheckpointPublicationFailure.JournalInFlight",
                description:
                    "Only a reverified candidate whose manifest, exact parent, " +
                    "current head, frozen roster and prepared records all validate " +
                    "is promoted and compare-head published. A surviving stage or " +
                    "promoted artifact alone advances no campaign or character " +
                    "revision.");

            Add(
                entries,
                "authority.campaign.online-load-guard",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.PlayerRootField },
                new[] { StateOwnershipKind.Campaign, StateOwnershipKind.ContextualSplit },
                StateBoundaryFallback.RejectAndReport,
                recurses: true,
                file: "Patches/Saves/SaveSystemPatches.cs",
                siteToken: "CanReplaceCampaignWhileOnline()",
                fallbackToken: "co-op is active",
                description:
                    "Replacing the running campaign while a session is active " +
                    "fails closed until an authenticated generation barrier " +
                    "exists.");

            Add(
                entries,
                "authority.player-buff.field-ownership",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.PlayerRootField },
                new[] { StateOwnershipKind.Character, StateOwnershipKind.Derived },
                StateBoundaryFallback.RejectAndReport,
                recurses: false,
                file: "Multiplayer/Ownership/StateFieldManifest.PlayerBuff.cs",
                siteToken: "ValidatePlayerBuffAnchor(",
                fallbackToken: "StateFieldDiagnosticCode.AnchorMismatch",
                description: "Buff identity and expiration inherit the character buffs lane; tick scratch is derived, not installed.");

            Add(
                entries,
                "authority.buff-tick.script",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.PlayerGameResParameter },
                new[] { StateOwnershipKind.Character },
                StateBoundaryFallback.RejectAndReport,
                recurses: false,
                file: "Patches/Online/Gameplay/PersonalBuffUsagePatches.cs",
                siteToken: "private static bool TryAdvanceBuffTick(",
                fallbackToken: "if (!TryGetApprovedTickAdjustment(tickExpression,",
                description:
                    "Only the audited buff definitions and their approved " +
                    "tick expressions may advance a tick; the owner save/buff " +
                    "set, timing and expression are pinned before the " +
                    "character resource adjustment. Arbitrary SmartExpression " +
                    "execution is not admitted.");

            Add(
                entries,
                "persistence.character-buff.codec",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.PlayerRootField, StateOwnershipSurface.BuffDefinitionResourceAtom },
                new[] { StateOwnershipKind.Character, StateOwnershipKind.Derived },
                StateBoundaryFallback.RejectAndReport,
                recurses: false,
                file: "Multiplayer/Ownership/PersonalBuffRecordBoundary.cs",
                siteToken: "internal static bool TryDeserialize(",
                fallbackToken: "if (!TryValidateJson(json, out error))",
                description: "Strict bounded buff JSON and native record coverage run before native materialization; the installer separately checks definitions and continuing authority.");

            Add(
                entries,
                "world.serializable-wgo.capture",
                StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.ItemField },
                new[] { StateOwnershipKind.Campaign, StateOwnershipKind.ContextualSplit },
                StateBoundaryFallback.RejectAndReport,
                recurses: true,
                file: "Multiplayer/Ownership/NativeSerializableWgoBoundary.cs",
                siteToken: "internal static bool TryCapture(",
                fallbackToken: "WgoStateSchema.EnsureCoverage(out error)",
                description: "Native world capture checks root and nested record schemas and bounds contextual item trees before encoding.");

            Add(
                entries,
                "world.serializable-wgo.install",
                StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.ItemField },
                new[] { StateOwnershipKind.Campaign, StateOwnershipKind.ContextualSplit },
                StateBoundaryFallback.RejectAndReport,
                recurses: true,
                file: "Multiplayer/Ownership/NativeSerializableWgoBoundary.cs",
                siteToken: "internal static bool TryDeserialize(",
                fallbackToken: "WgoStateSchema.TryRead(json",
                description: "World ingress preflights known fields and packet identity, strips recursive items before native JSON, then bounded-decodes those items; this is not sender-authority certification.");

            Add(entries, "network.wgo.wire-record.capture-coverage",
                StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.ItemField },
                new[] { StateOwnershipKind.Campaign, StateOwnershipKind.ContextualSplit,
                        StateOwnershipKind.SessionRuntime, StateOwnershipKind.Derived },
                StateBoundaryFallback.RejectAndReport, recurses: true,
                file: "Multiplayer/World/WGOStateSync.cs",
                siteToken: "private bool TryCaptureEntry(",
                fallbackToken: "!EnsureCaptureWireCoverage()",
                description: "Host capture refuses an unclassified or wrongly typed WGO snapshot/entry record before native serialization.");

            Add(entries, "network.wgo.wire-record.codec-coverage",
                StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.ItemField },
                new[] { StateOwnershipKind.Campaign, StateOwnershipKind.ContextualSplit,
                        StateOwnershipKind.SessionRuntime, StateOwnershipKind.Derived },
                StateBoundaryFallback.RejectAndReport, recurses: true,
                file: "Multiplayer/World/WGOStateSync.cs",
                siteToken: "private static byte[] SerializeSnapshot(",
                fallbackToken: "!EnsureSnapshotPayloadCoverage()",
                description: "Snapshot and entry record coverage gates the unchanged protocol-40 writer; counts and byte lengths remain typed framing fields.");

            Add(entries, "network.wgo.wire-record.ingress-coverage",
                StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.ItemField },
                new[] { StateOwnershipKind.Campaign, StateOwnershipKind.ContextualSplit,
                        StateOwnershipKind.SessionRuntime, StateOwnershipKind.Derived },
                StateBoundaryFallback.RejectAndReport, recurses: true,
                file: "Multiplayer/World/WGOStateSync.cs",
                siteToken: "private void HandleEnvelope(",
                fallbackToken: "if (!EnsureEnvelopeHeaderCoverage() || !context.IsCurrent() ||\n                !IsOriginLifetimeCurrent(senderID.m_SteamID, originLifetime)) return;",
                description: "The common WGO header, current snapshot context and exact origin lifetime are checked before receive staging or snapshot parsing.");

            Add(entries, "network.wgo.wire-record.apply-coverage",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.ItemField },
                new[] { StateOwnershipKind.Campaign, StateOwnershipKind.ContextualSplit,
                        StateOwnershipKind.SessionRuntime, StateOwnershipKind.Derived },
                StateBoundaryFallback.RejectAndReport, recurses: true,
                file: "Multiplayer/World/WGOStateSync.cs",
                siteToken: "private void ProcessActiveApply()",
                fallbackToken: "!EnsureApplyWireCoverage()",
                description: "Budgeted apply rechecks the exact snapshot and entry record coverage before any native mutation in that Update frame.");

            Add(
                entries,
                "persistence.character-record.commit-admission",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.PlayerRootField, StateOwnershipSurface.PlayerGameResParameter },
                new[] { StateOwnershipKind.Character },
                StateBoundaryFallback.RejectAndReport,
                recurses: false,
                file: "Multiplayer/Players/JoinerProfileManager.CaptureCommit.cs",
                siteToken: "private sealed class ProfileCommitScope",
                fallbackToken: "profile.SaveScoped(path, CurrentCommit)",
                description: "Live character commit writes remain scoped to the exact profile commit, mixed-custody and source-capsule authorities through serialization, enrollment, logging and final publication checks.");

            Add(
                entries,
                "persistence.character-record.scoped-write",
                StateBoundaryKind.PersistenceWrite,
                new[] { StateOwnershipSurface.PlayerRootField, StateOwnershipSurface.ItemField },
                new[] { StateOwnershipKind.Character },
                StateBoundaryFallback.RejectAndReport,
                recurses: false,
                file: "Multiplayer/Players/JoinerProfileManager.cs",
                siteToken: "public void SaveScoped(",
                fallbackToken: "RequireWriteAuthority();",
                description: "The actual outer profile writer uses unique staging and rechecks continuing authority before staging and publication, including filesystem fallback; earlier effects are not claimed to roll back.");

            Add(
                entries,
                "authority.campaign-map.field-ownership",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.CampaignSaveField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport,
                recurses: false,
                file: "Multiplayer/Ownership/StateFieldManifest.CampaignMap.cs",
                siteToken: "ValidateCampaignMapAnchor(",
                fallbackToken: "StateFieldDiagnosticCode.AnchorMismatch",
                description: "The map root, spawners, integer coordinates and technology drops inherit the campaign map lane; an independently pinned native vocabulary rejects schema drift.");

            Add(
                entries,
                "persistence.campaign-map.capture",
                StateBoundaryKind.PersistenceWrite,
                new[] { StateOwnershipSurface.CampaignSaveField, StateOwnershipSurface.ItemField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport,
                recurses: false,
                file: "Patches/Saves/CampaignMapManifestPatches.cs",
                siteToken: "SaveSceneToMe_Prefix(",
                fallbackToken: "() => scope.IsCaptureCurrent(target),\n                    () => scope.IsCaptureCurrentForPublication(target),\n                    () => scope.IsCaptureEnvelopeCurrent(target),\n                    out string failure))\n            {\n                scope.RetireCaptureContinuation();\n                throw Refused(\"captured map publication\", failure);",
                description: "Online native capture uses a detached map, recursively admits all three private lists and publishes only while the exact session and native targets remain current.");

            Add(
                entries,
                "persistence.campaign-map.decode",
                StateBoundaryKind.PersistenceRead,
                new[] { StateOwnershipSurface.CampaignSaveField, StateOwnershipSurface.ItemField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport,
                recurses: false,
                file: "Patches/Saves/CampaignMapManifestPatches.cs",
                siteToken: "FromBinary_Prefix(",
                fallbackToken: "TryPublishCandidate(__instance, candidate, scope.IsCurrent",
                description: "Native binary/JSON map decode runs against a detached candidate and checks nested fields before replacing any target list; raw unknown binary member rejection is not claimed.");

            Add(
                entries,
                "authority.campaign-map.restore-before-clear",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.CampaignSaveField, StateOwnershipSurface.ItemField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport,
                recurses: false,
                file: "Patches/Saves/CampaignMapManifestPatches.cs",
                siteToken: "RestoreScene_Prefix(",
                fallbackToken: "CampaignMapStateBoundary.TryValidate(map, out string error)",
                description: "The full current map is admitted and legacy items prepared before RestoreScene; a second recursive guard at ClearSceneMap refuses logger callback corruption before scene destruction. Native later partial effects are not rolled back.");

            Add(
                entries,
                "authority.campaign-map.technology-drops",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.CampaignSaveField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport,
                recurses: false,
                file: "Patches/Saves/CampaignMapManifestPatches.cs",
                siteToken: "DeserializeTechPoints_Prefix(",
                fallbackToken: "RequireAdmittedTechPoints(",
                description: "Deferred native technology drops retain their own current-map/session scope and reject invalid type or position before the affected native mutation.");

            Add(entries, "native.saved-weather.recursive-admission",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.CampaignSaveField, StateOwnershipSurface.WeatherSnapshotField },
                new[] { StateOwnershipKind.Campaign, StateOwnershipKind.SessionRuntime, StateOwnershipKind.Derived, StateOwnershipKind.ContextualSplit },
                StateBoundaryFallback.RejectAndReport, recurses: true,
                file: "Multiplayer/Ownership/CampaignNestedStateBoundary.cs",
                siteToken: "TryValidate(",
                fallbackToken: "NativeWeatherSaveBoundary.TryValidateSaved(save, out error)",
                description: "Existing online native save capture, encode, decode and install gates recursively admit the private weather branch; passive exact-type inspection rejects malformed nested rows without evaluating LUT assets.");

            Add(entries, "network.weather.native-component-targets",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.WeatherSnapshotField },
                new[] { StateOwnershipKind.Campaign, StateOwnershipKind.SessionRuntime, StateOwnershipKind.Derived, StateOwnershipKind.ContextualSplit },
                StateBoundaryFallback.RejectAndReport, recurses: true,
                file: "Multiplayer/Environment/WeatherSnapshotState.cs",
                siteToken: "internal static bool NativeWeatherComponentsCurrent(EnvironmentEngine engine)",
                fallbackToken: "!NativeWeatherComponentSchemaCovered()",
                description: "Capture and every prepared native lifetime check admit the exact engine/state/controller/parameter declarations and nested target runtime types; native saved-weather scopes use the same guard. This classifies no new wire ownership and grants no authority to remote component references.");

            Add(entries, "native.saved-weather.capture",
                StateBoundaryKind.PersistenceWrite,
                new[] { StateOwnershipSurface.CampaignSaveField, StateOwnershipSurface.WeatherSnapshotField },
                new[] { StateOwnershipKind.Campaign, StateOwnershipKind.SessionRuntime, StateOwnershipKind.Derived, StateOwnershipKind.ContextualSplit },
                StateBoundaryFallback.RejectAndReport, recurses: true,
                file: "Patches/Saves/NativeWeatherSavePatches.cs",
                siteToken: "Capture_Prefix(",
                fallbackToken: "scope.RequireCapturedState(state, row)",
                description: "Actual native serializers fill a detached list, rechecking the save/session/source graph and exact targets after each callback; only a complete validated list replaces the old capture.");

            Add(entries, "native.saved-weather.install",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.CampaignSaveField, StateOwnershipSurface.WeatherSnapshotField },
                new[] { StateOwnershipKind.Campaign, StateOwnershipKind.SessionRuntime, StateOwnershipKind.Derived, StateOwnershipKind.ContextualSplit },
                StateBoundaryFallback.RejectAndReport, recurses: true,
                file: "Patches/Saves/NativeWeatherSavePatches.cs",
                siteToken: "Install_Prefix(",
                fallbackToken: "PrepareScope(__instance, loaded_data, true)",
                description: "Before DeserializeData replaces live weather, its document must be the exact current save branch and every row must match a native target; this is continuation binding, not authentication of a remote sender.");

            Add(entries, "native.saved-weather.state-continuation",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.CampaignSaveField, StateOwnershipSurface.WeatherSnapshotField },
                new[] { StateOwnershipKind.Campaign, StateOwnershipKind.SessionRuntime, StateOwnershipKind.Derived, StateOwnershipKind.ContextualSplit },
                StateBoundaryFallback.RejectAndReport, recurses: true,
                file: "Patches/Saves/NativeWeatherSavePatches.cs",
                siteToken: "State_Finalizer(",
                fallbackToken: "__state?.Require(true)",
                description: "Native state installation checks source content and target identity before the write and after every postfix, refusing reentry or replacement before subsequent rows; admitted earlier native effects are not rolled back.");

            Add(entries, "network.weather.wire-record.capture-coverage",
                StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.WeatherSnapshotField },
                new[] { StateOwnershipKind.Campaign, StateOwnershipKind.ContextualSplit,
                        StateOwnershipKind.SessionRuntime, StateOwnershipKind.Derived },
                StateBoundaryFallback.RejectAndReport, recurses: true,
                file: "Multiplayer/Environment/WeatherSnapshotState.cs",
                siteToken: "public static bool TryCapture(out WeatherSnapshotState capture)",
                fallbackToken: "!WeatherSnapshotCodec.EnsureWireFieldCoverage()",
                description: "Native capture checks the complete weather DTO vocabulary before reading snapshot fields or reserving sender sequence state.");

            Add(entries, "network.weather.wire-record.codec-coverage",
                StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.WeatherSnapshotField },
                new[] { StateOwnershipKind.Campaign, StateOwnershipKind.ContextualSplit,
                        StateOwnershipKind.SessionRuntime, StateOwnershipKind.Derived },
                StateBoundaryFallback.RejectAndReport, recurses: true,
                file: "Multiplayer/Environment/WeatherSnapshotCodec.cs",
                siteToken: "public static bool TryEncode(ulong lobby, ulong host, ulong epoch, ulong sequence,",
                fallbackToken: "!EnsureWireFieldCoverage()",
                description: "The GWTH3 writer refuses an incomplete or retyped weather DTO before producing bytes.");

            Add(entries, "network.weather.wire-record.decode-coverage",
                StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.WeatherSnapshotField },
                new[] { StateOwnershipKind.Campaign, StateOwnershipKind.ContextualSplit,
                        StateOwnershipKind.SessionRuntime, StateOwnershipKind.Derived },
                StateBoundaryFallback.RejectAndReport, recurses: true,
                file: "Multiplayer/Environment/WeatherSnapshotCodec.cs",
                siteToken: "public static bool TryDecode(byte[] payload, ulong expectedLobby,",
                fallbackToken: "!EnsureWireFieldCoverage()",
                description: "The GWTH3 decoder refuses every new, missing, retyped or inherited weather DTO field before publishing a candidate.");

            Add(entries, "network.weather.wire-record.prepare-coverage",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.WeatherSnapshotField },
                new[] { StateOwnershipKind.Campaign, StateOwnershipKind.ContextualSplit,
                        StateOwnershipKind.SessionRuntime, StateOwnershipKind.Derived },
                StateBoundaryFallback.RejectAndReport, recurses: true,
                file: "Multiplayer/Environment/WeatherSnapshotState.cs",
                siteToken: "public bool TryPrepare(WeatherSnapshot snapshot, out Prepared prepared)",
                fallbackToken: "!WeatherSnapshotCodec.EnsureWireFieldCoverage()",
                description: "All context-specific DTO schemas are checked before LUT assets, timeline replacements or native targets are prepared.");

            Add(entries, "network.weather.wire-record.apply-coverage",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.WeatherSnapshotField },
                new[] { StateOwnershipKind.Campaign, StateOwnershipKind.ContextualSplit,
                        StateOwnershipKind.SessionRuntime, StateOwnershipKind.Derived },
                StateBoundaryFallback.RejectAndReport, recurses: true,
                file: "Multiplayer/Environment/WeatherSnapshotState.cs",
                siteToken: "internal bool Apply(Func<bool> isStillAuthorized)",
                fallbackToken: "!WeatherSnapshotCodec.EnsureWireFieldCoverage()",
                description: "Prepared and deferred presentation paths recheck exact weather DTO coverage at native application and callback continuations.");

            Add(entries, "network.weather.native-record.capture-coverage",
                StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.WeatherSnapshotField },
                new[] { StateOwnershipKind.Campaign, StateOwnershipKind.ContextualSplit,
                        StateOwnershipKind.SessionRuntime, StateOwnershipKind.Derived },
                StateBoundaryFallback.RejectAndReport, recurses: true,
                file: "Multiplayer/Environment/WeatherSnapshotState.cs",
                siteToken: "public static bool TryCapture(out WeatherSnapshotState capture)",
                fallbackToken: "!NativeWeatherRecordSchemaCovered()",
                description: "Capture admits exact native record shapes before copying or reading their nested native records.");

            Add(entries, "network.weather.native-record.prepare-coverage",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.WeatherSnapshotField },
                new[] { StateOwnershipKind.Campaign, StateOwnershipKind.ContextualSplit,
                        StateOwnershipKind.SessionRuntime, StateOwnershipKind.Derived },
                StateBoundaryFallback.RejectAndReport, recurses: true,
                file: "Multiplayer/Environment/WeatherSnapshotState.cs",
                siteToken: "public bool TryPrepare(WeatherSnapshot snapshot, out Prepared prepared)",
                fallbackToken: "!NativeWeatherRecordSchemaCovered() || !IsStillCurrent()",
                description: "Detached weather preparation requires covered native schemas and a current exact nested-record set after resource callbacks.");

            Add(entries, "network.weather.native-record.projection-coverage",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.WeatherSnapshotField },
                new[] { StateOwnershipKind.Campaign, StateOwnershipKind.ContextualSplit,
                        StateOwnershipKind.SessionRuntime, StateOwnershipKind.Derived },
                StateBoundaryFallback.RejectAndReport, recurses: true,
                file: "Multiplayer/Environment/WeatherSharedProjection.cs",
                siteToken: "internal static WeatherSharedProjection Capture(EnvironmentEngine env)",
                fallbackToken: "!WeatherSnapshotState.NativeWeatherRecordSchemaCovered()",
                description: "Shared publication projection checks the native schema and exact current list-entry types before reading shared records.");

            Add(entries, "network.weather.native-record.apply-coverage",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.WeatherSnapshotField },
                new[] { StateOwnershipKind.Campaign, StateOwnershipKind.ContextualSplit,
                        StateOwnershipKind.SessionRuntime, StateOwnershipKind.Derived },
                StateBoundaryFallback.RejectAndReport, recurses: true,
                file: "Multiplayer/Environment/WeatherSnapshotState.cs",
                siteToken: "internal bool Apply(Func<bool> isStillAuthorized)",
                fallbackToken: "!NativeWeatherRecordSchemaCovered()",
                description: "Prepared and deferred application rechecks exact native record schemas and current/prepared nested types before writes and after callbacks.");

            Add(entries, "network.baseline-envelope.factory-coverage",
                StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.StateBaselineEnvelope },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Derived },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Session/StateBaselineMessage.cs",
                siteToken: "public static bool TryCreateSnapshot(StateReceiverReady request, StateBaselineKind snapshotKind, byte[] payload,",
                fallbackToken: "!EnsureRecordTypeCoverage() || request == null || !request.EnsureEnvelopeCoverage()",
                description: "Offer construction and exact receipt reuse require both the immutable outer record and nested receiver identity schemas; payload ownership stays with the subsystem codec.");

            Add(entries, "network.baseline-envelope.codec-write-coverage",
                StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.StateBaselineEnvelope },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Derived },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Session/StateBaselineCodec.cs",
                siteToken: "public static byte[] Write(StateBaselineMessage message)",
                fallbackToken: "if (message == null || !message.EnsureEnvelopeCoverage()) return null;",
                description: "The outer writer refuses a drifted record before emitting a frame; fixed protocol constants and field order remain pinned by literal wire tests.");

            Add(entries, "network.baseline-envelope.codec-read-coverage",
                StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.StateBaselineEnvelope },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Derived },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Session/StateBaselineCodec.cs",
                siteToken: "public static bool TryRead(ref MsgReader reader, out StateBaselineMessage message)",
                fallbackToken: "if (!StateBaselineMessage.EnsureRecordTypeCoverage()) return false;",
                description: "Envelope schema drift is rejected before frame parsing or publication of a decoded candidate.");

            Add(entries, "network.baseline-envelope.coordinator-capture-coverage",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.StateBaselineEnvelope },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Derived },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Session/OnlineCoopManager.StateBaselines.cs",
                siteToken: "private void TickInitialBaseline(",
                fallbackToken: "if (!StateBaselineMessage.EnsureRecordTypeCoverage() || pending?.Request == null ||",
                description: "A retained request is checked before receiver lifetime reads, reset, retry timing, native capture or sequence reservation.");

            Add(entries, "network.baseline-envelope.coordinator-receive-coverage",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.StateBaselineEnvelope },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Derived },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Session/OnlineCoopManager.StateBaselines.cs",
                siteToken: "private void OnStateBaselineReceived(CSteamID sender, StateBaselineMessage message)",
                fallbackToken: "if (!StateBaselineMessage.EnsureRecordTypeCoverage() || message == null ||",
                description: "Retained offers and receipts are checked before receiver bookkeeping or apply, then checked again after callbacks before offer, applied-receipt or ACK commits.");

            Add(entries, "network.party-head-replay.host-send-coverage",
                StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.StateBaselineEnvelope },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Session/OnlineCoopManager.PartyCheckpointConvergence.cs",
                siteToken: "private void SendPartyHeadReplay(",
                fallbackToken: "if (chain == null || link == 0UL ||",
                description: "The host sends a replay only after its notice, only for a chained run the head chain can name within the bound, and only while the admission still holds.");

            Add(entries, "network.party-head-replay.client-receive-coverage",
                StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.StateBaselineEnvelope },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Session/OnlineCoopManager.PartyCheckpointConvergence.cs",
                siteToken: "private bool NoteClientPartyHeadDeltas(",
                fallbackToken: "if (session == null || session.Role != ActorOperationSessionRole.Client ||",
                description: "A replay is applied only from the session host, to the recipient it names, while recovery is open toward exactly its head; a refused or broken run changes nothing and leaves the checkpoint path.");

            Add(entries, "network.baseline-envelope.transport-send-coverage",
                StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.StateBaselineEnvelope },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Derived },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.StateBaselines.cs",
                siteToken: "public bool TrySendStateBaseline(StateBaselineMessage message",
                fallbackToken: "if (message == null || !message.EnsureEnvelopeCoverage()) return false;",
                description: "The direct-send and ZoneNav guarded-queue paths reject invalid records, null codec output and post-callback guard loss before sending.");

            Add(entries, "network.baseline-envelope.transport-dispatch-coverage",
                StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.StateBaselineEnvelope },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Derived },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.StateBaselines.cs",
                siteToken: "private void HandleStateBaselineMessage(CSteamID sender, ref MsgReader reader)",
                fallbackToken: "if (!StateBaselineMessage.EnsureRecordTypeCoverage() || !TryGetStateReceiverSession(out var session) ||",
                description: "Every baseline subscriber receives only a current authenticated sender and a record whose envelope shape is still admitted.");

            Add(entries, "network.world-object-resync.request-coverage",
                StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.StateBaselineEnvelope },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Session/OnlineCoopManager.StateBaselines.cs",
                siteToken: "internal bool TrySendWorldObjectResync(ulong worldGenerationId, uint afterSequence)",
                fallbackToken: "if (session == null || session.Role != ActorOperationSessionRole.Client || state == null ||",
                description: "A member asks the host for a full world-object snapshot only from its current client session and ready request, and only for the generation it holds; the caller spaces the requests.");

            Add(entries, "network.world-object-resync.host-answer-coverage",
                StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.StateBaselineEnvelope },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Session/OnlineCoopManager.StateBaselines.cs",
                siteToken: "private bool NoteHostWorldObjectResync(",
                fallbackToken: "if (session == null || session.Role != ActorOperationSessionRole.Host || sync == null ||",
                description: "The host answers a resync request with a broadcast full snapshot once, after the session, the admission, the generation, the sequence and the per-member window all match; any other request changes nothing.");

            Add(entries, "network.ready-envelope.codec-coverage",
                StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.StateBaselineEnvelope },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Session/StateReceiverReadyCodec.cs",
                siteToken: "public static byte[] Write(StateReceiverReady record)",
                fallbackToken: "if (record == null || !record.EnsureEnvelopeCoverage()) return null;",
                description: "The five-identity receiver-ready writer and reader guard the unchanged 42-byte record layout.");

            Add(entries, "network.ready-envelope.transport-coverage",
                StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.StateBaselineEnvelope },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.StateReadiness.cs",
                siteToken: "private bool IsCurrentStateReceiverSender(",
                fallbackToken: "record != null && record.EnsureEnvelopeCoverage() && record.MatchesSession(session)",
                description: "Ready sends recheck the retained identity after caller callbacks, while receive dispatch revalidates it before every subscriber.");

            Add(entries, "network.ready-envelope.coordinator-admission",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.StateBaselineEnvelope },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Session/OnlineCoopManager.StateReadiness.cs",
                siteToken: "private void OnStateReceiverReadyReceived(CSteamID sender, StateReceiverReady request)",
                fallbackToken: "if (request == null || !request.EnsureEnvelopeCoverage() ||",
                description: "The coordinator rejects an invalid retained ready record before pruning, enrollment or scheduling any subsystem baseline.");

            Add(entries, "network.time-sync.factory-coverage",
                StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.TimeSyncClockField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Protocol/TimeSyncMessage.cs",
                siteToken: "internal static bool TryCreate(ulong lobbyId, ulong hostSteamId, ulong sessionEpoch,",
                fallbackToken: "if (!EnsureRecordTypeCoverage() || lobbyId == 0 ||",
                description: "Factory construction and immutable field capture require the exact six-field TimeSync record schema.");

            Add(entries, "network.time-sync.codec-write-coverage",
                StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.TimeSyncClockField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Protocol/TimeSyncMessage.cs",
                siteToken: "internal static byte[] Write(TimeSyncMessage message)",
                fallbackToken: "if (!TimeSyncMessage.EnsureRecordTypeCoverage()) return null;",
                description: "Ordinary and wake-body writers refuse a drifted six-field schema before writing its members.");

            Add(entries, "network.time-sync.codec-read-coverage",
                StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.TimeSyncClockField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Protocol/TimeSyncMessage.cs",
                siteToken: "internal static bool TryRead(ref MsgReader reader, out TimeSyncMessage message)",
                fallbackToken: "if (!TimeSyncMessage.EnsureRecordTypeCoverage()) return false;",
                description: "The body reader refuses schema drift before consuming bytes or publishing a decoded candidate.");

            Add(entries, "network.time-sync.transport-send-coverage",
                StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.TimeSyncClockField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.Time.cs",
                siteToken: "internal bool TryBroadcastTimeSync(int day, float timeK, Func<bool> isStillCurrent, out TimeSyncMessage message)",
                fallbackToken: "if (!TimeSyncMessage.EnsureRecordTypeCoverage() || sendingTimeSync ||",
                description: "Transport publication checks the payload before native queries and sequence reservation, then rechecks frozen leases before sending.");

            Add(entries, "network.time-sync.transport-receive-queue-coverage",
                StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.TimeSyncClockField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.Time.cs",
                siteToken: "private void HandleTimeSyncMessage(CSteamID sender, ref MsgReader reader)",
                fallbackToken: "if (!TimeSyncMessage.EnsureRecordTypeCoverage() || authorizingTimeSync ||",
                description: "Receive queue and sequence-floor mutation follow exact schema and sender/session admission.");

            Add(entries, "network.time-sync.transport-dispatch-coverage",
                StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.TimeSyncClockField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.Time.cs",
                siteToken: "private void FlushPendingTimeSync()",
                fallbackToken: "if (!TimeSyncMessage.EnsureRecordTypeCoverage() || flushingTimeSync || !hasPendingTimeSync) return;",
                description: "The pump refuses before dequeue if schema coverage is unavailable; each begun dispatch then rechecks the original admission after callbacks.");

            Add(entries, "network.time-sync.wake-accept-coverage",
                StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.TimeSyncClockField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.Time.cs",
                siteToken: "internal bool TryAcceptWakeTime(CSteamID sender, TimeSyncMessage sample, out Func<bool> isStillCurrent)",
                fallbackToken: "if (!TimeSyncMessage.EnsureRecordTypeCoverage() || authorizingTimeSync || sample == null)",
                description: "The reliable wake floor and retained lease remain untouched when the exact clock payload schema is unavailable.");

            Add(entries, "network.time-sync.wake-send-coverage",
                StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.TimeSyncClockField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Environment/GameTimeSync.cs",
                siteToken: "private void HostWakeEveryone(HashSet<ulong> cycleMembers)",
                fallbackToken: "if (!TimeSyncMessage.EnsureRecordTypeCoverage() || !Current()) return;",
                description: "The reliable wake reuses its frozen ordinary sample only while its exact payload schema and host lease remain current.");

            Add(entries, "network.time-sync.host-clock-capture-coverage",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.TimeSyncClockField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Environment/GameTimeSync.Clock.cs",
                siteToken: "private bool TryBroadcastHostClock(out TimeSyncMessage message, out Func<bool> isStillCurrent)",
                fallbackToken: "if (!TimeSyncMessage.EnsureRecordTypeCoverage() || publishingHostClock ||",
                description: "Host capture pins one frozen day/fraction sample after native lazy lookups and validates the exact record schema.");

            Add(entries, "network.time-sync.clock-target-admission",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.TimeSyncClockField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Environment/GameTimeSync.Clock.cs",
                siteToken: "private bool TryCaptureClockTarget(CSteamID? expectedHost, out NativeClockCatchUpTarget target,",
                fallbackToken: "(additionalCurrent != null && !TimeSyncMessage.EnsureRecordTypeCoverage()) ||",
                description: "Network-derived catch-up captures a target only while the retained message or wake lease and schema are current.");

            Add(entries, "network.time-sync.clock-continuation-coverage",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.TimeSyncClockField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Environment/GameTimeSync.Clock.cs",
                siteToken: "internal bool IsStillBound()",
                fallbackToken: "bool covered = additionalCurrent == null || TimeSyncMessage.EnsureRecordTypeCoverage();",
                description: "Network-derived native setters and continuations retain the message schema gate through each callback return.");

            Add(entries, "network.time-sync.native-daily-replay-admission",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.TimeSyncClockField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Environment/NativeClockCatchUpTarget.cs",
                siteToken: "public void ReplayDay()",
                fallbackToken: "if (!IsStillBound()) throw new InvalidOperationException(\"Native clock catch-up target is no longer current.\");",
                description: "Each admitted network-driven day replay rechecks its retained target immediately before vanilla effects; internal callback effects are not atomic or rollbackable.");

            Add(entries, "network.player-movement.factory-coverage",
                StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.PlayerMovementField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Derived },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Protocol/PlayerMovementMessage.cs",
                siteToken: "internal static bool TryCreate(ulong lobbyId, ulong hostSteamId, ulong sessionEpoch,",
                fallbackToken: "if (!EnsureRecordTypeCoverage() || lobbyId == 0 ||",
                description: "Movement sample capture and pose validation require the exact immutable framing, sender-session and derived-member vocabulary.");

            Add(entries, "network.player-movement.codec-write-coverage",
                StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.PlayerMovementField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Derived },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Protocol/PlayerMovementMessage.cs",
                siteToken: "internal static byte[] Write(PlayerMovementMessage message)",
                fallbackToken: "if (!PlayerMovementMessage.EnsureRecordTypeCoverage()) return null;",
                description: "The unchanged v2 writer refuses a shape drift before encoding the fixed body or outer opcode.");

            Add(entries, "network.player-movement.codec-read-coverage",
                StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.PlayerMovementField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Derived },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Protocol/PlayerMovementMessage.cs",
                siteToken: "internal static bool TryRead(ref MsgReader reader, out PlayerMovementMessage message)",
                fallbackToken: "if (!PlayerMovementMessage.EnsureRecordTypeCoverage() ||",
                description: "The v2 reader refuses schema drift before consuming body bytes or constructing a decoded candidate.");

            Add(entries, "network.player-movement.transport-send-reservation",
                StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.PlayerMovementField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Derived },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.Movement.cs",
                siteToken: "internal bool TrySendPlayerPose(Vector3 position, Vector2 direction, bool isMoving, Vector2 velocity,",
                fallbackToken: "if (!PlayerMovementMessage.EnsureRecordTypeCoverage() ||",
                description: "Send sequence reservation, frozen record publication and every callback continuation retain the exact movement schema gate.");

            Add(entries, "network.player-movement.transport-receive-floor",
                StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.PlayerMovementField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Derived },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.Movement.cs",
                siteToken: "private void HandlePlayerMovementMessage(CSteamID sender, ref MsgReader reader)",
                fallbackToken: "if (!PlayerMovementMessage.EnsureRecordTypeCoverage() || authorizingMovement ||",
                description: "Authenticated receive-floor and retained-record admission occur only after schema and actor/session checks.");

            Add(entries, "network.player-movement.transport-dispatch",
                StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.PlayerMovementField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Derived },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.Movement.cs",
                siteToken: "foreach (Action<CSteamID, PlayerMovementMessage> handler in handlers.GetInvocationList())",
                fallbackToken: "if (!PlayerMovementMessage.EnsureRecordTypeCoverage() || !current) return;",
                description: "Each subscriber and its continuation revalidate schema, authenticated incarnation and exact retained sample after callbacks.");

            Add(entries, "network.player-movement.consumer-avatar-coverage",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.PlayerMovementField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Derived },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Session/OnlineCoopManager.Movement.cs",
                siteToken: "private void OnRemotePlayerMovementReceived(CSteamID sender, PlayerMovementMessage sample)",
                fallbackToken: "if (!PlayerMovementMessage.EnsureRecordTypeCoverage() || !Current()) return;",
                description: "Remote position, locomotion and ghost projection require the admitted exact avatar and movement record schema at every continuation.");

            Add(entries, "network.player-movement.consumer-animation-coverage",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.PlayerMovementField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Derived },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Session/OnlineCoopManager.Animation.cs",
                siteToken: "private void ApplyOrderedPlayerPose(CSteamID sender, PlayerMovementMessage sample, PlayerComponent player,",
                fallbackToken: "if (!PlayerMovementMessage.EnsureRecordTypeCoverage() || !current()) return;",
                description: "Ordered remote animation/item presentation and deferred native callbacks remain fenced by schema and the exact pose lease.");

            Add(entries, "network.fishing-recipe-unlock.codec-write-coverage",
                StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.FishingRecipeUnlockField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Gameplay/FishingRecipeUnlockMessage.cs",
                siteToken: "public static bool TryEncode(ulong lobby, ulong host, ulong epoch, ulong actor,",
                fallbackToken: "if (!EnsureRecordTypeCoverage() || !IsValidRequest(lobby, host, epoch, actor, fishId, craftId)) return false;",
                description: "Client intent encoding requires the exact six-field immutable request vocabulary without changing craft-fish-v1 bytes.");

            Add(entries, "network.fishing-recipe-unlock.codec-read-coverage",
                StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.FishingRecipeUnlockField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Gameplay/FishingRecipeUnlockMessage.cs",
                siteToken: "public static bool TryDecode(byte[] payload, out FishingRecipeUnlockMessage message)",
                fallbackToken: "if (!EnsureRecordTypeCoverage() || payload == null ||",
                description: "The exact request shape is audited before bounded ASCII parsing or candidate-record capture.");

            Add(entries, "network.fishing-recipe-unlock.client-outbox-admission",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.FishingRecipeUnlockField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Multiplayer/Progression/TechSync.FishingRecipes.cs",
                siteToken: "internal bool QueueFishingRecipeUnlock(FishingRecipeTarget target, string fishId, string craftId)",
                fallbackToken: "if (FishingRecipeUnlockMessage.EnsureRecordTypeCoverage() &&",
                description: "A completed native catch remains pending and is not queued when the optional peer-record schema refuses.");

            Add(entries, "network.fishing-recipe-unlock.outbox-pump-coverage",
                StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.FishingRecipeUnlockField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Multiplayer/Progression/TechSync.FishingRecipes.cs",
                siteToken: "private void PumpFishingRecipeUnlocks()",
                fallbackToken: "if (pendingFishingRecipes.Count == 0 || !FishingRecipeUnlockMessage.EnsureRecordTypeCoverage()) return;",
                description: "Retained client intent is not dequeued or retried through a changed schema; stale-session retirement remains separate.");

            Add(entries, "network.fishing-recipe-unlock.snapshot-confirmation-coverage",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.FishingRecipeUnlockField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Multiplayer/Progression/TechSync.FishingRecipes.cs",
                siteToken: "private void ConfirmFishingRecipeUnlocks(ActorOperationSessionBinding binding, GameSave save,",
                fallbackToken: "if (!FishingRecipeUnlockMessage.EnsureRecordTypeCoverage() || pendingFishingRecipes.Count == 0) return;",
                description: "Canonical snapshot confirmation cannot acknowledge or remove a retained request during schema refusal.");

            Add(entries, "network.fishing-recipe-unlock.transport-send-coverage",
                StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.FishingRecipeUnlockField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.FishingRecipes.cs",
                siteToken: "public bool TrySendFishingRecipeUnlock(byte[] payload, Func<bool> isStillCurrent)",
                fallbackToken: "if (!FishingRecipeUnlockMessage.EnsureRecordTypeCoverage() || dispatchingFishingRecipeUnlock ||",
                description: "Host-only guarded queue admission rechecks the exact schema around route, roster and retained-catch callbacks.");

            Add(entries, "network.fishing-recipe-unlock.host-receive-admission",
                StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.FishingRecipeUnlockField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Progression/TechSync.FishingRecipes.cs",
                siteToken: "private void ReceiveFishingRecipeUnlock(CSteamID sender, byte[] payload)",
                fallbackToken: "if (receivingFishingRecipe || !IsHost || !FishingRecipeUnlockMessage.EnsureRecordTypeCoverage() ||",
                description: "Authenticated actor/session claims and native fish/recipe resolution remain required before a host campaign write.");

            Add(entries, "network.fishing-recipe-unlock.host-mutation-continuation",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.FishingRecipeUnlockField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Progression/TechSync.FishingRecipes.cs",
                siteToken: "private void ReceiveFishingRecipeUnlock(CSteamID sender, byte[] payload)",
                fallbackToken: "if (!FishingRecipeUnlockMessage.EnsureRecordTypeCoverage() || !catchable || !resolved ||",
                description: "The host rechecks schema after native recipe lookup and through deferred presentation refresh, without replaying a catch.");

            Add(entries, "network.fishing-presentation.local-capture-coverage",
                StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.FishingPresentationField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Gameplay/FishingPresentationSync.cs",
                siteToken: "private void PublishLocal(SessionTarget session)",
                fallbackToken: "if (!FishingPresentationCodec.EnsureWireFieldCoverage() || !IsCurrentSession(session)) return;",
                description: "Capture is limited to the exact sixteen-field sender-session presentation record; private depth selection and bait state remain local.");

            Add(entries, "network.fishing-presentation.codec-write-coverage",
                StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.FishingPresentationField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Gameplay/FishingPresentationState.cs",
                siteToken: "internal static byte[] Serialize(FishingPresentationState state)",
                fallbackToken: "if (!EnsureWireFieldCoverage() || !IsValid(state))",
                description: "The unchanged v1 writer checks exact mutable-field ownership before producing the 42-byte fixed prefix and UTF-8 fish-ID tail.");

            Add(entries, "network.fishing-presentation.codec-read-coverage",
                StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.FishingPresentationField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Gameplay/FishingPresentationState.cs",
                siteToken: "internal static bool TryDeserialize(byte[] payload, out FishingPresentationState state)",
                fallbackToken: "if (!EnsureWireFieldCoverage() || payload == null ||",
                description: "The v1 decoder refuses a changed field shape before frame parsing or candidate-record publication.");

            Add(entries, "network.fishing-presentation.sender-sequence-reservation",
                StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.FishingPresentationField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Gameplay/FishingPresentationSync.cs",
                siteToken: "private void Send(FishingPresentationState state, bool reliable, SessionTarget session,",
                fallbackToken: "if (!FishingPresentationCodec.EnsureWireFieldCoverage() || !IsCurrentSession(session)) return;",
                description: "The local sequence advances with its existing wrap semantics only after successful schema-gated serialization.");

            Add(entries, "network.fishing-presentation.receiver-admission",
                StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.FishingPresentationField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Gameplay/FishingPresentationSync.cs",
                siteToken: "private void Receive(CSteamID sender, byte[] payload)",
                fallbackToken: "!FishingPresentationCodec.EnsureWireFieldCoverage() ||",
                description: "Receive still authenticates the remote lobby member, compatibility, active session binding and wrap-safe sender sequence before admission.");

            Add(entries, "network.fishing-presentation.receiver-retention-continuation",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.FishingPresentationField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Gameplay/FishingPresentationSync.cs",
                siteToken: "private bool IsCurrentAcceptedPresentation(SessionTarget session, CSteamID sender,",
                fallbackToken: "!IsCurrentRemoteIdentity(sender.m_SteamID, remote, expectedState) ||",
                description: "After callback-capable sender membership/logging, receiver writes retain the captured prior state, accepted sequence and exact remote object.");

            Add(entries, "network.fishing-presentation.transport-handoff-coverage",
                StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.FishingPresentationField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.cs",
                siteToken: "public void BroadcastFishingPresentation(byte[] payload, bool reliable)",
                fallbackToken: "if (!Multiplayer.FishingPresentationCodec.EnsureWireFieldCoverage() || payload == null) return;",
                description: "The bounded Steam handoff rejects an unclassified fishing payload before framing it as reliable or unreliable P2P bytes.");

            Add(entries, "network.fishing-presentation.remote-render-continuation",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.FishingPresentationField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Gameplay/FishingPresentationSync.cs",
                siteToken: "private bool RenderRemote(CSteamID sender, RemoteFishing remote, SessionTarget session,",
                fallbackToken: "if (!FishingPresentationCodec.EnsureWireFieldCoverage() ||",
                description: "Animation and passive UI sinks recheck the captured session, authenticated sender, retained state, mapped player and actor after callback-capable Unity calls.");

            Add(entries, "network.fishing-presentation.cleanup-on-schema-refusal",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.FishingPresentationField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RecomputeAndReport, recurses: false,
                file: "Multiplayer/Gameplay/FishingPresentationSync.cs",
                siteToken: "private void RemoveRemote(ulong id, string reason = \"session reset\", RemoteFishing expected = null,",
                fallbackToken: "RestoreRemoteActorVisuals(cleanup);",
                description: "Schema refusal still retires stale views using the actor, player, session and online manager captured at render ownership; it restores the captured animator without resolving a successor target.");

            Add(entries, "session.world-entry.attempt-factory-schema",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.WorldEntryLoadAttemptField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Session/WorldEntryLoadAttempt.cs",
                siteToken: "internal static bool TryCreateDecoded(",
                fallbackToken: "if (!EnsureRecordTypeCoverage() ||",
                description: "The immutable descriptor factory refuses before reading a custom roster and rechecks after its callback-capable enumeration.");

            Add(entries, "network.world-entry.game-start-codec-write-schema",
                StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.WorldEntryLoadAttemptField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Session/WorldEntryLoadCodec.cs",
                siteToken: "public static byte[] WriteStart(WorldEntryLoadAttempt attempt)",
                fallbackToken: "if (attempt == null || !WorldEntryLoadAttempt.EnsureRecordTypeCoverage()) return null;",
                description: "The exact descriptor child schema is required before the unchanged version-one GameStart writer emits bytes.");

            Add(entries, "network.world-entry.game-start-codec-read-schema",
                StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.WorldEntryLoadAttemptField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Session/WorldEntryLoadCodec.cs",
                siteToken: "public static bool TryReadStart(",
                fallbackToken: "if (!WorldEntryLoadAttempt.EnsureRecordTypeCoverage() ||",
                description: "The exact descriptor child schema is required before parsing or publishing a decoded version-one GameStart value.");

            Add(entries, "session.world-entry.host-reservation-schema",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.WorldEntryLoadAttemptField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.WorldEntry.cs",
                siteToken: "public bool TryReserveWorldEntryLoad(",
                fallbackToken: "if (!WorldEntryLoadAttempt.EnsureRecordTypeCoverage() ||",
                description: "Host reservation checks schema before native roster reads and again before consuming the owner-session epoch and publishing the exact descriptor.");

            Add(entries, "network.world-entry.game-start-broadcast-schema",
                StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.WorldEntryLoadAttemptField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.WorldEntry.cs",
                siteToken: "public bool BroadcastGameStart(WorldEntryLoadAttempt attempt)",
                fallbackToken: "if (!WorldEntryLoadAttempt.EnsureRecordTypeCoverage() ||",
                description: "The descriptor and exact session are rechecked before the local dispatch claim and irreversible reliable queue handoff; no native queue rollback is claimed.");

            Add(entries, "network.world-entry.game-start-receive-consumption-schema",
                StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.WorldEntryLoadAttemptField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.WorldEntry.cs",
                siteToken: "private void HandleGameStartMessage(",
                fallbackToken: "!WorldEntryLoadAttempt.EnsureRecordTypeCoverage() ||",
                description: "The authenticated host/session/roster checks remain required and schema refusal precedes claimed-session consumption and retained descriptor publication.");

            Add(entries, "network.world-entry.running-join-child-descriptor-schema",
                StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.WorldEntryLoadAttemptField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.RunningGameJoin.cs",
                siteToken: "internal void HandleRunningGameJoinResponse(CSteamID sender, ref MsgReader reader)",
                fallbackToken: "if (!WorldEntryLoadAttempt.EnsureRecordTypeCoverage() ||",
                description: "Accepted running-join responses compose the exact child descriptor gate; the outer response schema remains separately open.");

            Add(entries, "network.world-entry.game-start-subscriber-schema",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.WorldEntryLoadAttemptField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.WorldEntry.cs",
                siteToken: "private void DispatchGameStartReceived(",
                fallbackToken: "if (!WorldEntryLoadAttempt.EnsureRecordTypeCoverage() ||\n                    !IsCurrentWorldEntryAttempt(attempt)) return;",
                description: "Each GameStart subscriber receives the retained attempt only while its exact session/attempt remains current and the descriptor schema is covered.");

            Add(entries, "authority.world-entry.retained-attempt-schema",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.WorldEntryLoadAttemptField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.WorldEntry.cs",
                siteToken: "public bool IsCurrentWorldEntryAttempt(WorldEntryLoadAttempt attempt)",
                fallbackToken: "if (!WorldEntryLoadAttempt.EnsureRecordTypeCoverage() || attempt == null ||",
                description: "Loading and retained descriptor consumers compose exact descriptor shape with authenticated current-session and required-roster checks; recovery cleanup remains independently available.");

            Add(entries, "network.world-entry.ready-codec-write-schema",
                StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.WorldEntryReadyFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Session/WorldEntryLoadCodec.cs",
                siteToken: "public static byte[] WriteReady(",
                fallbackToken: "if (attempt == null || !WorldEntryReadyWireProtocolVocabulary.EnsureCoverage() ||\n                !WorldEntryLoadAttempt.EnsureRecordTypeCoverage()) return null;",
                description: "The existing fixed 34-byte v1 ReadyToPlay frame refuses an unclassified scalar schema before writing its unchanged opcode, version, and four attempt identities.");

            Add(entries, "network.world-entry.ready-codec-read-schema",
                StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.WorldEntryReadyFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Session/WorldEntryLoadCodec.cs",
                siteToken: "public static bool TryReadReady(",
                fallbackToken: "if (expectedAttempt == null || !WorldEntryReadyWireProtocolVocabulary.EnsureCoverage() ||\n                    !WorldEntryLoadAttempt.EnsureRecordTypeCoverage()) return false;",
                description: "Ready bytes must match the exact v1 scalar vocabulary and already retained load attempt; they do not establish sender authority.");

            Add(entries, "network.world-entry.ready-broadcast-schema",
                StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.WorldEntryReadyFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.WorldEntry.cs",
                siteToken: "public void BroadcastReadyToPlay(WorldEntryLoadAttempt attempt)",
                fallbackToken: "if (!WorldEntryReadyWireProtocolVocabulary.EnsureCoverage() ||",
                description: "The exact retained attempt and schema are rechecked after current-session callbacks and before each frozen-roster Ready handoff.");

            Add(entries, "network.world-entry.ready-receive-schema",
                StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.WorldEntryReadyFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.WorldEntry.cs",
                siteToken: "private void HandleWorldEntryReady(CSteamID senderID, ref MsgReader reader)",
                fallbackToken: "!IsWorldEntryPeerCurrent(senderID, attempt) ||\n                !WorldEntryReadyWireProtocolVocabulary.EnsureCoverage() ||",
                description: "The authenticated remote sender, active session, current retained attempt, frozen roster target, and scalar schema are checked before every Ready subscriber.");

            Add(entries, "network.world-entry.running-join-ready-schema",
                StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.WorldEntryReadyFrameField, StateOwnershipSurface.WorldEntryLoadAttemptField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.RunningGameJoin.cs",
                siteToken: "internal bool TryHandleRunningGameJoinReady(",
                fallbackToken: "if (!WorldEntryReadyWireProtocolVocabulary.EnsureCoverage() ||\n                !WorldEntryLoadCodec.TryReadReady(ref reader, accepted.Attempt) ||",
                description: "The accepted exact sender/session/pair remains the authority; scalar-schema refusal leaves ReadyReceived, expiry, and PrepareSent untouched while unrelated timeout cleanup remains available.");

            Add(entries, "network.world-entry.barrier-codec-write-schema",
                StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.WorldEntryBarrierFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Session/WorldEntryLoadCodec.cs",
                siteToken: "public static byte[] WriteBarrier(",
                fallbackToken: "!WorldEntryBarrierWireProtocolVocabulary.EnsureCoverage()",
                description: "The existing 35-byte v1 Barrier frame refuses an unclassified scalar schema before writing the unchanged opcode, shared header and phase byte.");

            Add(entries, "network.world-entry.barrier-codec-read-schema",
                StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.WorldEntryBarrierFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Session/WorldEntryLoadCodec.cs",
                siteToken: "public static bool TryReadBarrier(",
                fallbackToken: "!WorldEntryBarrierWireProtocolVocabulary.EnsureCoverage()",
                description: "Barrier bytes must match the exact scalar vocabulary, one of three bounded phases and an already retained load attempt.");

            Add(entries, "network.world-entry.barrier-broadcast-schema",
                StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.WorldEntryBarrierFrameField, StateOwnershipSurface.WorldEntryLoadAttemptField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.WorldEntry.cs",
                siteToken: "public void BroadcastWorldEntryBarrier(",
                fallbackToken: "WorldEntryBarrierWireProtocolVocabulary.EnsureCoverage()",
                description: "Host Prepare/Release retains its frozen initial cohort and three unreliable attempts; each native or reliable queue handoff requires a final Barrier-specific session/schema/target proof.");

            Add(entries, "network.world-entry.barrier-prepared-egress-schema",
                StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.WorldEntryBarrierFrameField, StateOwnershipSurface.WorldEntryLoadAttemptField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.WorldEntry.cs",
                siteToken: "public void SendWorldEntryPreparedToHost(",
                fallbackToken: "WorldEntryBarrierWireProtocolVocabulary.EnsureCoverage()",
                description: "A client sends only Prepared to its exact admitted host and rechecks the independent Barrier schema immediately before each native attempt.");

            Add(entries, "network.world-entry.barrier-receive-schema",
                StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.WorldEntryBarrierFrameField, StateOwnershipSurface.WorldEntryLoadAttemptField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.WorldEntry.cs",
                siteToken: "private void HandleWorldEntryBarrierMessage(CSteamID senderID, ref MsgReader reader)",
                fallbackToken: "WorldEntryBarrierWireProtocolVocabulary.EnsureCoverage()",
                description: "Only the authenticated current session peer, exact attempt and role-appropriate Barrier phase reach subscribers; schema and peer checks are repeated between handlers.");

            Add(entries, "network.world-entry.running-join-barrier-ingress-schema",
                StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.WorldEntryBarrierFrameField, StateOwnershipSurface.WorldEntryLoadAttemptField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.RunningGameJoin.cs",
                siteToken: "internal bool TryHandleRunningGameJoinBarrier(",
                fallbackToken: "WorldEntryBarrierWireProtocolVocabulary.EnsureCoverage()",
                description: "An accepted newcomer Prepared receipt retains its exact sender/session/pair and cannot publish release, expiry or membership progress while the Barrier schema is unavailable; cleanup stays independent.");

            Add(entries, "network.world-entry.running-join-barrier-egress-schema",
                StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.WorldEntryBarrierFrameField, StateOwnershipSurface.WorldEntryLoadAttemptField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.RunningGameJoin.cs",
                siteToken: "private bool SendRunningGameJoinBarrier(",
                fallbackToken: "WorldEntryBarrierWireProtocolVocabulary.EnsureCoverage()",
                description: "Late-join Prepare/Release stays host-only and targeted at the accepted frozen peer; guarded queue/native boundaries require a fresh passive session/schema/expiry/release proof.");

            foreach (var site in new[]
            {
                new { Id = "authority.cosmetics.capture", Kind = StateBoundaryKind.AuthorityAdmission, File = "Multiplayer/Cosmetics/CharacterCosmeticsState.cs", Site = "public static bool TryCreate(", Guard = "!EnsureCoverage()" },
                new { Id = "authority.cosmetics.install", Kind = StateBoundaryKind.AuthorityAdmission, File = "Multiplayer/Cosmetics/CharacterCosmeticsScope.cs", Site = "public bool TryInstall(", Guard = "!CharacterCosmeticsState.EnsureCoverage()" },
                new { Id = "authority.cosmetics.commit", Kind = StateBoundaryKind.AuthorityAdmission, File = "Multiplayer/Cosmetics/CharacterCosmeticsScope.cs", Site = "public bool TryCommit(", Guard = "!CharacterCosmeticsState.EnsureCoverage()" },
                new { Id = "persistence.cosmetics.profile", Kind = StateBoundaryKind.PersistenceWrite, File = "Multiplayer/Players/JoinerProfileManager.cs", Site = "public void SaveScoped(", Guard = "byte[] appearanceBytes = cosmeticsState.ToBytes();" },
                new { Id = "network.cosmetics.encode", Kind = StateBoundaryKind.NetworkEgress, File = "Multiplayer/Cosmetics/CharacterCosmeticsWireCodec.cs", Site = "internal static byte[] Write(", Guard = "CharacterCosmeticsState.TryDecode" },
                new { Id = "network.cosmetics.decode", Kind = StateBoundaryKind.NetworkIngress, File = "Multiplayer/Cosmetics/CharacterCosmeticsWireCodec.cs", Site = "internal static bool TryRead(", Guard = "reader.Length == 12" },
                new { Id = "authority.cosmetics.receive", Kind = StateBoundaryKind.AuthorityAdmission, File = "Multiplayer/Cosmetics/CosmeticsSync.Network.cs", Site = "private void OnCosmeticsReceived(", Guard = "!IsRemoteAppearanceCurrent(receipt)" },
                new { Id = "authority.cosmetics.retained-driver", Kind = StateBoundaryKind.AuthorityAdmission, File = "Multiplayer/Cosmetics/CosmeticsSync.Network.cs", Site = "private void ApplyRemoteAppearance(", Guard = "!ReferenceEquals(currentDriver, driver)" },
                new { Id = "network.cosmetics.queue", Kind = StateBoundaryKind.NetworkEgress, File = "Network/Steam/SteamP2PManager.Cosmetics.cs", Site = "private void QueueCosmetics(", Guard = "IsCosmeticsPeerAdmissionCurrent(admission)" },
                new { Id = "network.cosmetics.dispatch", Kind = StateBoundaryKind.NetworkIngress, File = "Network/Steam/SteamP2PManager.Cosmetics.cs", Site = "private void HandleCosmeticsMessage(", Guard = "IsCosmeticsPeerAdmissionCurrent(admission)" }
            })
                Add(entries, site.Id, site.Kind, new[] { StateOwnershipSurface.CharacterCosmeticsField },
                    new[] { StateOwnershipKind.Character }, StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                    file: site.File, siteToken: site.Site, fallbackToken: site.Guard,
                    description: "Exact immutable appearance selections admitted only for the current character/session and target; cleanup and local presets remain separate.");

            Add(
                entries,
                "persistence.manual-save.native-write",
                StateBoundaryKind.PersistenceWrite,
                new[] { StateOwnershipSurface.CampaignSaveField,
                        StateOwnershipSurface.PlayerRootField },
                new[] { StateOwnershipKind.Campaign,
                        StateOwnershipKind.Character,
                        StateOwnershipKind.ContextualSplit },
                StateBoundaryFallback.RejectAndReport,
                recurses: true,
                file: "Features/ManualSave/ManualSaveNativeWriteCoordinator.cs",
                siteToken: "internal static bool Start(",
                fallbackToken: "if (!SaveCutWriterGate.IsWriterAllowed)",
                description:
                    "The tracked manual-save writer pins the local campaign, " +
                    "actor/session and publication reservation before the " +
                    "native SaveGame call; the cut gate refuses while a " +
                    "coordinated save is active. This is a local full-save " +
                    "write, not a campaign-head publication.");

            Add(entries, "network.manual-save-activity.write", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.ManualSaveActivityField }, new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Multiplayer/Session/ManualSaveActivityCodec.cs", siteToken: "internal static byte[] Write(bool active)",
                fallbackToken: "!EnsureCoverage()", description: "Only admitted canonical two-byte saving activity is encoded.");
            Add(entries, "network.manual-save-activity.read", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.ManualSaveActivityField }, new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Multiplayer/Session/ManualSaveActivityCodec.cs", siteToken: "internal static bool TryRead(",
                fallbackToken: "value > 1", description: "Exact opcode/length/canonical boolean before publication.");
            Add(entries, "network.manual-save-activity.receive", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.ManualSaveActivityField }, new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Multiplayer/Session/ManualSaveIndicatorSync.cs", siteToken: "public static void HandleRemote(",
                fallbackToken: "if (!current()) return;", description: "Authenticated nonlocal compatible actor and exact epoch/session/UI before remote activity changes.");
            Add(entries, "network.manual-save-activity.queue", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.ManualSaveActivityField }, new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Multiplayer/Session/ManualSaveIndicatorSync.cs", siteToken: "private static void Broadcast(",
                fallbackToken: "reliable.TryQueueGuardedBatch", description: "Final current epoch/session/depth proof after route callbacks; local accounting/cleanup remains independent.");

            Add(entries, "network.world-roster.write", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.WorldParticipantRosterField }, new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Network/Steam/WorldParticipantRosterCodec.cs", siteToken: "internal static byte[] Write(",
                fallbackToken: "TrySnapshot(() => actors.Count", description: "Bounded frozen roster serialization with exact field coverage.");
            Add(entries, "network.world-roster.read", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.WorldParticipantRosterField }, new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Network/Steam/WorldParticipantRosterCodec.cs", siteToken: "internal static bool TryRead(",
                fallbackToken: "!EnsureCoverage()", description: "Exact bounded and sorted roster admission before record publication.");
            Add(entries, "network.world-roster.queue", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.WorldParticipantRosterField }, new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.RunningGameJoin.cs", siteToken: "private void BroadcastWorldParticipantRoster()",
                fallbackToken: "IsWorldRosterSendProofCurrent", description: "Exact current host membership and revision rechecked after reliable route callbacks.");
            Add(entries, "network.world-roster.receive", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.WorldParticipantRosterField }, new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.RunningGameJoin.cs", siteToken: "internal void HandleWorldParticipantRoster(",
                fallbackToken: "IsWorldRosterClientProofCurrent", description: "Current host/session/schema required for deferral and installation, with exact pending rechecks.");
            Add(entries, "authority.world-roster.capture", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.WorldParticipantRosterField }, new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Network/Steam/WorldPresentationMembership.cs", siteToken: "internal bool TryBuildHostRoster(",
                fallbackToken: "WorldParticipantRosterCodec.EnsureCoverage()", description: "Schema proof precedes detached host membership capture.");
            Add(entries, "authority.world-roster.install", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.WorldParticipantRosterField }, new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Network/Steam/WorldPresentationMembership.cs", siteToken: "internal bool ApplyHostRoster(",
                fallbackToken: "generation != mutationGeneration", description: "Frozen input and exact sink generation precede session binding, clear and revision mutation; reset stays independent.");
            Add(entries, "authority.world-roster.party-census", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.WorldParticipantRosterField }, new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.RunningGameJoin.cs", siteToken: "internal bool TryCaptureActivePartyCensus(",
                fallbackToken: "now >= accepted.ExpiresAt", description: "Detached host capture of the built world roster and the live accepted joins for the active-party census; no lobby or manifest input and no state change.");

            Add(entries, "network.world-entry.running-join-response-write", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.RunningGameJoinResponseField }, new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Network/Steam/RunningGameJoinCodec.cs", siteToken: "internal static byte[] WriteResponse(",
                fallbackToken: "!EnsureResponseFieldCoverage()", description: "Exact outer response and conditional child admission before encoding.");

            Add(entries, "network.world-entry.running-join-cancel-write", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.RunningGameJoinCancelField }, new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Network/Steam/RunningGameJoinCodec.cs", siteToken: "internal static byte[] WriteCancel(",
                fallbackToken: "!RunningGameJoinCancelVocabulary.EnsureCoverage()", description: "Eight exact scalars admitted before cancel serialization.");
            Add(entries, "network.world-entry.running-join-cancel-read", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.RunningGameJoinCancelField }, new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Network/Steam/RunningGameJoinCodec.cs", siteToken: "internal static bool TryReadCancel(",
                fallbackToken: "!RunningGameJoinCancelVocabulary.EnsureCoverage()", description: "Strict cancel decoding publishes no outputs on refusal.");
            Add(entries, "network.world-entry.running-join-cancel-queue", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.RunningGameJoinCancelField }, new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.RunningGameJoin.cs", siteToken: "private void SendRunningGameJoinCancel(",
                fallbackToken: "IsRunningJoinCancelSendProofCurrent", description: "Queue proof rechecks exact session/operation after route callbacks.");
            Add(entries, "network.world-entry.running-join-cancel-consume", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.RunningGameJoinCancelField }, new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.RunningGameJoin.cs", siteToken: "internal void HandleRunningGameJoinCancel(",
                fallbackToken: "!RunningGameJoinCancelVocabulary.EnsureCoverage()", description: "Only the current authenticated actor's exact accepted request may be removed.");
            Add(entries, "authority.world-entry.running-join-cancel-cleanup", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.RunningGameJoinCancelField }, new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.RunningGameJoin.cs", siteToken: "internal void CancelPendingRunningGameJoin()",
                fallbackToken: "worldEntryAttemptGeneration == cancellingGeneration", description: "Local exact-operation cleanup remains available independently of outbound schema refusal.");

            Add(entries, "network.world-entry.running-join-response-read", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.RunningGameJoinResponseField }, new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Network/Steam/RunningGameJoinCodec.cs", siteToken: "internal static bool TryReadResponse(",
                fallbackToken: "!EnsureResponseFieldCoverage()", description: "Bounded response decode refuses unknown outer fields before publication.");
            Add(entries, "network.world-entry.running-join-response-queue", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.RunningGameJoinResponseField }, new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.RunningGameJoin.cs", siteToken: "private void QueueRunningGameJoinResponse(",
                fallbackToken: "IsRunningJoinResponseHostProofCurrent(session, lobby, reliable, peer, accepted)",
                description: "Final passive exact host/session/accepted-slot proof after reliable route preparation.");
            Add(entries, "network.world-entry.running-join-response-consume", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.RunningGameJoinResponseField }, new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.RunningGameJoin.cs", siteToken: "internal void HandleRunningGameJoinResponse(",
                fallbackToken: "IsRunningJoinResponseClientProofCurrent(session, lobby, pending)",
                description: "Preserve pending request on schema refusal; adopt only the current exact session/pair.");
            Add(entries, "authority.world-entry.running-join-response-subscriber", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.RunningGameJoinResponseField }, new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.RunningGameJoin.cs", siteToken: "private void RaiseRunningGameJoinResolved(",
                fallbackToken: "handler(new RunningGameJoinResponse", description: "Detached subscriber values, exact operation rechecks and independent local reset cleanup.");

            Add(entries, "authority.world-entry.running-join-request-admission",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.RunningGameJoinRequestFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.RunningGameJoin.cs",
                siteToken: "internal void HandleRunningGameJoinRequest(CSteamID sender, ref MsgReader reader)",
                fallbackToken: "if (!IsCurrentRunningJoinRequestSender(sender, session) ||",
                description: "The authenticated sender, current manager/session, request schema, ready/admission state, exact host save, and pair attempt are rechecked before nonce or accepted-slot mutation; valid busy/not-ready attempts may consume their nonce.");

            Add(entries, "authority.world-entry.running-join-request-avatar-continuation",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.RunningGameJoinRequestFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.RunningGameJoin.cs",
                siteToken: "internal void HandleRunningGameJoinRequest(CSteamID sender, ref MsgReader reader)",
                fallbackToken: "ForgetRunningGameJoinRequest(session, sender.m_SteamID,",
                description: "After callback-capable avatar admission, continuation rechecks the captured actor/session/schema and exact accepted slot; only a schema-only refusal forgets this request's own nonce, while cleanup cannot remove a replacement slot.");

            Add(entries, "network.world-entry.running-join-request-client-admission",
                StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.RunningGameJoinRequestFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.RunningGameJoin.cs",
                siteToken: "internal bool RequestRunningGameJoin()",
                fallbackToken: "reliable.TryQueueGuardedBatch(new[] { host }, message,",
                description: "The client request targets only its authenticated current host on the existing Ready lane; native owner/member/compatibility proof precedes route preparation and a passive exact session/manager/slot/schema guard admits the reliable batch.");

            Add(entries, "network.world-entry.running-join-request-codec-read-schema",
                StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.RunningGameJoinRequestFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/RunningGameJoinCodec.cs",
                siteToken: "internal static bool TryReadRequest(",
                fallbackToken: "if (!EnsureRequestFieldCoverage() ||",
                description: "The fixed 42-byte v1 request reader gates both before parsing and before publishing the five nonzero identity scalars; it creates no request DTO.");

            Add(entries, "network.world-entry.running-join-request-codec-write-schema",
                StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.RunningGameJoinRequestFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/RunningGameJoinCodec.cs",
                siteToken: "internal static byte[] WriteRequest(",
                fallbackToken: "if (!EnsureRequestFieldCoverage() ||",
                description: "The existing seven-scalar 42-byte v1 request writer emits only the authenticated client binding's five identities plus opcode and version when the exact scalar schema is covered.");

            Add(entries, "network.world-entry.running-join-request-host-receive",
                StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.RunningGameJoinRequestFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.RunningGameJoin.cs",
                siteToken: "internal void HandleRunningGameJoinRequest(CSteamID sender, ref MsgReader reader)",
                fallbackToken: "if (!RunningGameJoinRequestWireProtocolVocabulary.EnsureCoverage() ||",
                description: "Host receive authenticates sender against the embedded actor and current registry/session before callback-capable admission; schema or authority refusal precedes nonce, reservation and avatar work.");

            Add(entries, "network.refugee-snapshot.capture-schema",
                StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.RefugeeCampSnapshotField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign, StateOwnershipKind.Derived, StateOwnershipKind.ContextualSplit },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: true,
                file: "Multiplayer/Progression/DLCSync.cs",
                siteToken: "private byte[] CaptureRefugeeCamp(RefugeeCampData data, out string fingerprint)",
                fallbackToken: "if (!RefugeeCampSnapshot.EnsureRecordTypeCoverage()) return null;",
                description: "The v1 refugee capture refuses before reserving its next sequence when any root or nested record shape is unavailable.");

            Add(entries, "network.refugee-snapshot.subtype-send-schema",
                StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.RefugeeCampSnapshotField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign, StateOwnershipKind.Derived, StateOwnershipKind.ContextualSplit },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: true,
                file: "Multiplayer/Progression/DLCSync.Sending.cs",
                siteToken: "private void SendDlcSubtype(",
                fallbackToken: "if (!current() || !enabled() || !current() || !SchemaCovered(recordSchemaCovered)) return;",
                description: "Per-subtype schema refusal retains refugee retry intent and does not suppress the independent tavern subtype.");

            Add(entries, "network.refugee-snapshot.decode-schema",
                StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.RefugeeCampSnapshotField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign, StateOwnershipKind.Derived, StateOwnershipKind.ContextualSplit },
                StateBoundaryFallback.RejectAndReport, recurses: true,
                file: "Multiplayer/Progression/RefugeeSnapshotState.cs",
                siteToken: "internal static bool TryRead(BinaryReader reader, out RefugeeCampSnapshot snapshot)",
                fallbackToken: "if (!EnsureRecordTypeCoverage() || reader == null) return false;",
                description: "The record reader audits root and both nested entry types before consuming bytes or publishing a candidate.");

            Add(entries, "network.refugee-snapshot.native-apply-schema",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.RefugeeCampSnapshotField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign, StateOwnershipKind.Derived, StateOwnershipKind.ContextualSplit },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: true,
                file: "Multiplayer/Progression/RefugeeSnapshotState.cs",
                siteToken: "internal static bool TryApply(RefugeeCampData data, RefugeeCampSnapshot snapshot, Func<bool> isCurrent, out string error)",
                fallbackToken: "if (!RefugeeCampSnapshot.EnsureRecordTypeCoverage())\n            { error = \"Refugee snapshot record schema is not covered; no state was installed.\"; return false; }",
                description: "Detached native initialization and live publication require the exact refugee schema plus the existing session/native target proof.");

            Add(entries, "network.refugee-snapshot.native-publication-schema",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.RefugeeCampSnapshotField },
                new[] { StateOwnershipKind.Campaign, StateOwnershipKind.Derived, StateOwnershipKind.ContextualSplit },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: true,
                file: "Multiplayer/Progression/RefugeeSnapshotState.cs",
                siteToken: "internal static bool TryApply(RefugeeCampData data, RefugeeCampSnapshot snapshot, Func<bool> isCurrent, out string error)",
                fallbackToken: "if (!RefugeeCampSnapshot.EnsureRecordTypeCoverage())\n                { error = \"Refugee snapshot record schema is not covered; no state was installed.\"; return false; }",
                description: "After callback-capable detached Init and exact target revalidation, a passive schema recheck precedes the no-callback live field publication.");

            Add(entries, "network.refugee-snapshot.receive-receipt-schema",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.RefugeeCampSnapshotField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Multiplayer/Progression/DLCSync.RefugeeReceiving.cs",
                siteToken: "private void HandleRefugeeCampSync(BinaryReader reader, CSteamID senderID)",
                fallbackToken: "if (!RefugeeCampSnapshot.EnsureRecordTypeCoverage()) return;",
                description: "A schema refusal after caller callbacks cannot advance the accepted sequence floor or refugee music receipt.");

            Add(entries, "network.refugee-snapshot.music-continuation-schema",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.RefugeeCampSnapshotField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Multiplayer/Progression/DLCSync.RefugeeMusic.cs",
                siteToken: "internal void PrepareRefugeeMusicForEntry(WorldZone zone)",
                fallbackToken: "if (!RefugeeCampSnapshot.EnsureRecordTypeCoverage() || scope == null || !entry.Current(zone) || !scope.IsStillBound()) return;",
                description: "Local room presentation continuations remain bound to a currently admitted refugee record schema.");

            Add(entries, "network.tavern-snapshot.capture-schema",
                StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.TavernEngineSnapshotField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign, StateOwnershipKind.Derived, StateOwnershipKind.ContextualSplit },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: true,
                file: "Multiplayer/Progression/DLCSync.cs",
                siteToken: "private byte[] CaptureTavernEngine(",
                fallbackToken: "if (!TavernEngineSnapshot.EnsureRecordTypeCoverage()) return null;",
                description: "The v1 tavern capture refuses before reserving its next shared DLC sequence when either root or lock-entry shape is unavailable.");

            Add(entries, "network.tavern-snapshot.subtype-send-schema",
                StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.TavernEngineSnapshotField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign, StateOwnershipKind.Derived, StateOwnershipKind.ContextualSplit },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: true,
                file: "Multiplayer/Progression/DLCSync.Sending.cs",
                siteToken: "private void SendDlcSubtype(",
                fallbackToken: "if (!current() || !enabled() || !current() || !SchemaCovered(recordSchemaCovered)) return;",
                description: "Per-subtype schema refusal retains tavern retry state without suppressing the independent refugee subtype.");

            Add(entries, "network.tavern-snapshot.decode-schema",
                StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.TavernEngineSnapshotField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign, StateOwnershipKind.Derived, StateOwnershipKind.ContextualSplit },
                StateBoundaryFallback.RejectAndReport, recurses: true,
                file: "Multiplayer/Progression/TavernSnapshotState.cs",
                siteToken: "internal static bool TryRead(BinaryReader reader, out TavernEngineSnapshot snapshot)",
                fallbackToken: "if (!EnsureRecordTypeCoverage() || reader == null) return false;",
                description: "The record reader audits the root and nested lock-entry shape before consuming bytes or publishing a candidate.");

            Add(entries, "network.tavern-snapshot.native-apply-schema",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.TavernEngineSnapshotField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign, StateOwnershipKind.Derived, StateOwnershipKind.ContextualSplit },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: true,
                file: "Multiplayer/Progression/TavernSnapshotState.cs",
                siteToken: "internal static bool TryApply(PlayersTavernEngine engine, TavernEngineSnapshot snapshot,",
                fallbackToken: "if (!TavernEngineSnapshot.EnsureRecordTypeCoverage())\n            { error = \"Tavern snapshot record coverage is unavailable.\"; return false; }",
                description: "Detached native initialization requires the exact tavern schema plus the existing session and live-target proofs.");

            Add(entries, "network.tavern-snapshot.native-publication-schema",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.TavernEngineSnapshotField },
                new[] { StateOwnershipKind.Campaign, StateOwnershipKind.Derived, StateOwnershipKind.ContextualSplit },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: true,
                file: "Multiplayer/Progression/TavernSnapshotState.cs",
                siteToken: "internal static bool TryApply(PlayersTavernEngine engine, TavernEngineSnapshot snapshot,",
                fallbackToken: "if (!TavernEngineSnapshot.EnsureRecordTypeCoverage())\n                { error = \"Tavern snapshot record coverage changed before publication.\"; return false; }",
                description: "After callback-capable detached Init and target revalidation, a passive schema check precedes no-callback live publication.");

            Add(entries, "network.tavern-snapshot.receive-receipt-schema",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.TavernEngineSnapshotField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Multiplayer/Progression/DLCSync.TavernReceiving.cs",
                siteToken: "private void HandleTavernEngineSync(BinaryReader reader, CSteamID senderID)",
                fallbackToken: "if (!TavernEngineSnapshot.EnsureRecordTypeCoverage()) return;",
                description: "A refusal after caller callbacks cannot advance the accepted tavern sequence floor.");

            Add(entries, "network.craft-message.envelope-schema",
                StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.CraftMessageField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Derived },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Gameplay/CraftMessageCodec.cs",
                siteToken: "public static bool TryEncode(ulong lobbyId, ulong hostId, ulong epoch, ulong actorId,",
                fallbackToken: "if (!EnsureWireFieldCoverage() || lobbyId == 0",
                description: "The GCRF v1 envelope shape gate is independent of body-derived Sequence/Subtype and runs before emission.");

            Add(entries, "network.craft-event.grammar-schema",
                StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.CraftOperationField, StateOwnershipSurface.CraftSnapshotField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign, StateOwnershipKind.ContextualSplit },
                StateBoundaryFallback.RejectAndReport, recurses: true,
                file: "Multiplayer/Gameplay/CraftEventCodec.cs",
                siteToken: "public static bool TryDecode(byte[] payload, out CraftEvent result)",
                fallbackToken: "if (!EnsureWireFieldCoverage() || payload == null",
                description: "The five v4 event bodies are decoded under the exact immutable event shape; subtype 1 additionally retains its recursive state-entry gate.");

            Add(entries, "network.craft-event.send-variant-schema",
                StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.CraftMessageField, StateOwnershipSurface.CraftOperationField,
                    StateOwnershipSurface.CraftSnapshotField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign, StateOwnershipKind.ContextualSplit },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: true,
                file: "Multiplayer/Gameplay/CraftSync.Session.cs",
                siteToken: "private bool SendCraftEvent(CraftSnapshotContext context, byte subtype, Action<BinaryWriter> writeFields,",
                fallbackToken: "if (!CraftMessageCodec.EnsureWireFieldCoverage(subtype)) return false;",
                description: "Each event variant keeps its existing body grammar and checks envelope/event schema after callbacks before sequence reservation and queue proof.");

            Add(entries, "network.craft-event.receive-variant-schema",
                StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.CraftMessageField, StateOwnershipSurface.CraftOperationField,
                    StateOwnershipSurface.CraftSnapshotField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign, StateOwnershipKind.ContextualSplit },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: true,
                file: "Multiplayer/Gameplay/CraftSync.Snapshots.cs",
                siteToken: "private void OnCraftSyncReceived(CSteamID senderID, byte[] payload)",
                fallbackToken: "if (!CraftMessageCodec.EnsureWireFieldCoverage(message.Subtype)) return;",
                description: "Subtype-aware envelope/event (and snapshot-child where required) coverage is checked before sequence admission and after callback continuations.");

            Add(entries, "authority.craft-event.rejected-decision-continuation",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.CraftMessageField, StateOwnershipSurface.CraftOperationField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Multiplayer/Gameplay/CraftSync.cs",
                siteToken: "private void ApplyLeaseAnswer(long uniqueId, PendingLeaseRequest pending, bool granted, uint revision, string reason)",
                fallbackToken: "pending.Failed?.Invoke();\n                if (!pending.Target.IsCurrent()) return;\n                stationLeaseRetryAt[uniqueId] =",
                description: "A failure callback that revokes schema or target/session currentness cannot write a retry deadline; already-consumed event effects are not rolled back.");

            Add(entries, "network.craft-settlement.grammar-schema",
                StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.CraftOperationField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Gameplay/CraftSettlementCodec.cs",
                siteToken: "public static bool TryDecode(byte[] payload, out CraftSettlement result)",
                fallbackToken: "if (!EnsureWireFieldCoverage() || payload == null",
                description: "The four settlement frames (subtypes 6 to 9) are decoded under their own exact immutable shape, with tighter bounds than the event grammars and a value domain for every id, revision, count and outcome.");

            Add(entries, "authority.craft-settlement.order-admission",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.CraftOperationField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Multiplayer/Gameplay/CraftSync.Settlement.cs",
                siteToken: "private void HandleSettleOrder(CSteamID senderID, BinaryReader reader, CraftSnapshotContext context)",
                fallbackToken: "if (context.Host || !context.Authorize() || targetSteamId != context.Session.LocalActorSteamId) return;",
                description: "Only the authenticated host's order that names this game as the payer is queued; the payer's game proves the job against its own start before it credits anything.");

            Add(entries, "network.craft-snapshot.capture-schema",
                StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.CraftSnapshotField, StateOwnershipSurface.CraftMessageField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign, StateOwnershipKind.ContextualSplit },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: true,
                file: "Multiplayer/Gameplay/CraftSync.Capture.cs",
                siteToken: "protected override byte[] CaptureSnapshot(out string fingerprint)",
                fallbackToken: "if (!CraftMessageCodec.EnsureWireFieldCoverage(SubSnapshot)) return null;",
                description: "The sparse v4 station capture composes its GCRF envelope and child-record gates before reading native state or replacing pending send intent.");

            Add(entries, "network.craft-baseline.host-capture",
                StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.CraftSnapshotField, StateOwnershipSurface.CraftMessageField,
                    StateOwnershipSurface.StateBaselineEnvelope },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign,
                    StateOwnershipKind.ContextualSplit },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: true,
                file: "Multiplayer/Gameplay/CraftSync.Baselines.cs",
                siteToken: "internal bool TryCaptureCraftBaseline(Func<bool> isStillReady, out byte[] payload)",
                fallbackToken: "if (!TryCaptureCraftBaselineCensus(context, targets, isStillReady, refuseRemoteLeases: true,",
                description: "A targeted Craft offer is emitted only after a complete eligible-station census, including idle stations, passes the exact host session and native-content proof.");

            Add(entries, "authority.craft-baseline.scoped-install",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.CraftSnapshotField, StateOwnershipSurface.CraftMessageField,
                    StateOwnershipSurface.StateBaselineEnvelope },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign,
                    StateOwnershipKind.ContextualSplit },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: true,
                file: "Multiplayer/Gameplay/CraftSync.Baselines.cs",
                siteToken: "internal CraftBaselineApplyOutcome TryApplyCraftBaselineOffer(",
                fallbackToken: "message.Sequence != envelopeSequence))) return CraftBaselineApplyOutcome.Deferred;",
                description: "The scoped install binds the complete GCRF wrapper to the ready request and publishes its exact receiver lifetime only after native readback succeeds.");

            Add(entries, "authority.craft-snapshot.native-capture-schema",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.CraftSnapshotField },
                new[] { StateOwnershipKind.Campaign, StateOwnershipKind.SessionRuntime, StateOwnershipKind.ContextualSplit },
                StateBoundaryFallback.RejectAndReport, recurses: true,
                file: "Multiplayer/Gameplay/CraftNativeCapture.cs",
                siteToken: "public static bool TryCapture(WorldGameObject wgo, CraftComponent craft, out CraftNativeCapture capture)",
                fallbackToken: "if (!CraftSnapshot.EnsureRecordTypeCoverage() || !Ownership.NativeCraftStateBoundary.EnsureCoverage())\n            {\n                failure = CoverageFailure;\n                return false;",
                description: "Detached station capture requires both the exact wire records and the existing native campaign/item shape before reading a workstation.");

            Add(entries, "network.craft-snapshot.codec-write-schema",
                StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.CraftSnapshotField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign, StateOwnershipKind.ContextualSplit },
                StateBoundaryFallback.RejectAndReport, recurses: true,
                file: "Multiplayer/Gameplay/CraftSnapshotCodec.cs",
                siteToken: "public static bool TryEncode(CraftSnapshot snapshot, out byte[] payload)",
                fallbackToken: "if (!CraftSnapshot.EnsureRecordTypeCoverage() || snapshot == null) return false;",
                description: "The unchanged v4 writer admits bytes only while the independent root, state-entry and queue-entry record contract is covered.");

            Add(entries, "network.craft-snapshot.codec-read-schema",
                StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.CraftSnapshotField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign, StateOwnershipKind.ContextualSplit },
                StateBoundaryFallback.RejectAndReport, recurses: true,
                file: "Multiplayer/Gameplay/CraftSnapshotCodec.cs",
                siteToken: "public static bool TryDecode(byte[] payload, out CraftSnapshot snapshot)",
                fallbackToken: "if (!CraftSnapshot.EnsureRecordTypeCoverage() || payload == null ||",
                description: "The v4 reader refuses before copying or consuming a snapshot body when any nested record shape is unavailable.");

            Add(entries, "authority.craft-snapshot.prepared-currentness-schema",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.CraftSnapshotField, StateOwnershipSurface.CraftMessageField },
                new[] { StateOwnershipKind.Campaign, StateOwnershipKind.SessionRuntime, StateOwnershipKind.ContextualSplit },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: true,
                file: "Multiplayer/Gameplay/CraftSync.Preparation.cs",
                siteToken: "internal bool IsCurrent(bool fullTargets = false)",
                fallbackToken: "if (invalid || !CraftMessageCodec.EnsureWireFieldCoverage(SubSnapshot)) return false;",
                description: "Prepared rows recheck the cached wire contract after existing callback-capable session, definition and native proofs.");

            Add(entries, "network.craft-snapshot.receive-sequence-schema",
                StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.CraftSnapshotField, StateOwnershipSurface.CraftMessageField,
                    StateOwnershipSurface.CraftOperationField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign, StateOwnershipKind.ContextualSplit },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: true,
                file: "Multiplayer/Gameplay/CraftSync.Snapshots.cs",
                siteToken: "private void OnCraftSyncReceived(CSteamID senderID, byte[] payload)",
                fallbackToken: "if (!CraftMessageCodec.EnsureWireFieldCoverage(message.Subtype)) return;",
                description: "Each admitted subtype composes the GCRF envelope with its applicable snapshot/event child schema before sequence admission; unrelated event lanes remain child-independent.");

            Add(entries, "authority.craft-snapshot.native-apply-schema",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.CraftSnapshotField, StateOwnershipSurface.CraftMessageField },
                new[] { StateOwnershipKind.Campaign, StateOwnershipKind.SessionRuntime, StateOwnershipKind.ContextualSplit },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: true,
                file: "Multiplayer/Gameplay/CraftSync.cs",
                siteToken: "private bool ApplyEntry(",
                fallbackToken: "if (!CraftSnapshot.HasExactRuntimeTypes(entry) || !CraftMessageCodec.EnsureWireFieldCoverage(SubSnapshot) || !Ownership.NativeCraftStateBoundary.EnsureCoverage() ||",
                description: "The existing station authority and native-shape checks still bound live writes; passive wire-schema checks guard each continuation without adding callbacks.");

            Add(entries, "network.craft-snapshot.send-dispatch-schema",
                StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.CraftSnapshotField, StateOwnershipSurface.CraftMessageField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign, StateOwnershipKind.ContextualSplit },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: true,
                file: "Multiplayer/Gameplay/CraftSync.Sending.cs",
                siteToken: "private bool DispatchCapturedCraftSnapshot(byte[] payload)",
                fallbackToken: "if (!CraftMessageCodec.EnsureWireFieldCoverage(SubSnapshot)) return false;",
                description: "Schema refusal leaves an unconsumed captured station send candidate and does not commit sequence, dirty or fingerprint state.");

            Add(entries, "network.craft-snapshot.recovery-send-schema",
                StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.CraftSnapshotField, StateOwnershipSurface.CraftMessageField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign, StateOwnershipKind.ContextualSplit },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: true,
                file: "Multiplayer/Gameplay/CraftSync.Recovery.cs",
                siteToken: "private void SendCraftRecoveryPage()",
                fallbackToken: "if (!CraftMessageCodec.EnsureWireFieldCoverage(SubSnapshot)) return;",
                description: "Idle recovery refuses before reading page records or advancing its rotating cursor while the v4 child shapes are unavailable.");

            Add(entries, "network.craft-completion.capture-entry-schema",
                StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.CraftSnapshotField, StateOwnershipSurface.CraftMessageField,
                    StateOwnershipSurface.CraftOperationField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign, StateOwnershipKind.ContextualSplit },
                StateBoundaryFallback.RejectAndReport, recurses: true,
                file: "Multiplayer/Gameplay/CraftSync.Snapshots.cs",
                siteToken: "private CraftStateEntry CaptureEntry(WorldGameObject wgo, CraftComponent craft)",
                fallbackToken: "if (!CraftMessageCodec.EnsureWireFieldCoverage(SubCraftFinished) || !Ownership.NativeCraftStateBoundary.EnsureCoverage()) return null;",
                description: "The legacy completion DTO capture rechecks its shared record schema after native serialization callbacks and before reading fields.");

            Add(entries, "network.craft-completion.entry-write-schema",
                StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.CraftSnapshotField, StateOwnershipSurface.CraftMessageField,
                    StateOwnershipSurface.CraftOperationField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign, StateOwnershipKind.ContextualSplit },
                StateBoundaryFallback.RejectAndReport, recurses: true,
                file: "Multiplayer/Gameplay/CraftSync.cs",
                siteToken: "private static void WriteEntry(BinaryWriter bw, CraftStateEntry entry)",
                fallbackToken: "if (!CraftSnapshot.HasExactRuntimeTypes(entry) ||\n                !CraftMessageCodec.EnsureWireFieldCoverage(SubCraftFinished))\n                throw new InvalidOperationException(\"Craft snapshot record coverage is unavailable.\");",
                description: "The legacy completion writer cannot serialize shared mutable entry records without the exact v4 child schema.");

            Add(entries, "network.craft-completion.entry-read-schema",
                StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.CraftSnapshotField, StateOwnershipSurface.CraftMessageField,
                    StateOwnershipSurface.CraftOperationField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign, StateOwnershipKind.ContextualSplit },
                StateBoundaryFallback.RejectAndReport, recurses: true,
                file: "Multiplayer/Gameplay/CraftSync.cs",
                siteToken: "private static CraftStateEntry ReadEntry(BinaryReader reader)",
                fallbackToken: "if (!CraftMessageCodec.EnsureWireFieldCoverage(SubCraftFinished))\n                throw new InvalidDataException(\"Craft snapshot record coverage is unavailable.\");",
                description: "The legacy completion reader refuses before consuming its embedded entry fields if the shared child record schema is unavailable.");

            Add(entries, "network.craft-completion.event-send-schema",
                StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.CraftSnapshotField, StateOwnershipSurface.CraftMessageField,
                    StateOwnershipSurface.CraftOperationField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign, StateOwnershipKind.ContextualSplit },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: true,
                file: "Multiplayer/Gameplay/CraftSync.Session.cs",
                siteToken: "private bool SendCraftEvent(CraftSnapshotContext context, byte subtype, Action<BinaryWriter> writeFields,",
                fallbackToken: "if (!CraftMessageCodec.EnsureWireFieldCoverage(subtype)) return false;",
                description: "Each event variant rechecks envelope and event coverage (plus the established completion child gate) after authorization callbacks and before sequence reservation.");

            Add(entries, "network.craft-snapshot.transport-queue-schema",
                StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.CraftSnapshotField, StateOwnershipSurface.CraftMessageField,
                    StateOwnershipSurface.CraftOperationField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign, StateOwnershipKind.ContextualSplit },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: true,
                file: "Network/Steam/SteamP2PManager.Craft.cs",
                siteToken: "private bool TryQueueCraftMessage(byte[] payload, Func<bool> isStillCurrent, bool host, bool snapshot)",
                fallbackToken: "!CraftMessageRecordsCovered(message.Subtype)) return false;",
                description: "The transport rechecks envelope/event coverage after caller proofs and around reliable queue/send callbacks; snapshot child coverage remains limited to subtypes 0 and 1.");

            Add(entries, "network.craft-snapshot.transport-receive-schema",
                StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.CraftSnapshotField, StateOwnershipSurface.CraftMessageField,
                    StateOwnershipSurface.CraftOperationField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign, StateOwnershipKind.ContextualSplit },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: true,
                file: "Network/Steam/SteamP2PManager.Craft.cs",
                siteToken: "private bool IsCraftMessageCurrent(CSteamID sender, CraftMessage message, ActorOperationSessionBinding session,",
                fallbackToken: "message != null && CraftMessageRecordsCovered(message.Subtype) &&",
                description: "Receive admission rechecks envelope/event coverage before and after existing roster/session proof callbacks; snapshot child coverage remains limited to subtypes 0 and 1.");

            Add(entries, "network.craft-snapshot.subscriber-schema",
                StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.CraftSnapshotField, StateOwnershipSurface.CraftMessageField,
                    StateOwnershipSurface.CraftOperationField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign, StateOwnershipKind.ContextualSplit },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: true,
                file: "Network/Steam/SteamP2PManager.Craft.cs",
                siteToken: "private void HandleCraftSyncMessage(CSteamID sender, ref MsgReader reader)",
                fallbackToken: "if (!CraftMessageRecordsCovered(message.Subtype)) return;",
                description: "A subscriber that revokes envelope/event coverage cannot cause a later subscriber to observe the same decoded record; child snapshot coverage remains subtype-specific.");

            Add(entries, "authority.craft-completion.context-currentness-schema",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.CraftSnapshotField, StateOwnershipSurface.CraftMessageField,
                    StateOwnershipSurface.CraftOperationField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign, StateOwnershipKind.ContextualSplit },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: true,
                file: "Multiplayer/Gameplay/CraftSync.Preparation.cs",
                siteToken: "internal bool IsCurrent()",
                fallbackToken: "!CraftMessageCodec.EnsureWireFieldCoverage(SubSnapshot)) return false;",
                description: "Snapshot/completion continuations retain the envelope and child schema gates, while unrelated event continuations remain independent of snapshot records.");

            Add(entries, "network.technology-snapshot.capture-coverage",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.TechnologySnapshotField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Progression/TechSnapshotState.cs",
                siteToken: "public static bool TryCapture(",
                fallbackToken: "if (!TechSnapshotCodec.EnsureWireFieldCoverage())",
                description: "Native capture refuses unless the exact physical record and all eleven named progression slots remain classified.");

            Add(entries, "network.technology-snapshot.currentness-coverage",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.TechnologySnapshotField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Progression/TechSnapshotState.cs",
                siteToken: "public bool IsStillCurrent(GameSave candidate)",
                fallbackToken: "!TechSnapshotCodec.EnsureWireFieldCoverage()",
                description: "Detached capture leases remain invalid when the exact physical record or named slot vocabulary loses coverage.");

            Add(entries, "network.technology-snapshot.codec-write-coverage",
                StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.TechnologySnapshotField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Progression/TechSnapshotCodec.cs",
                siteToken: "public static bool TryEncode(",
                fallbackToken: "if (!EnsureWireFieldCoverage())",
                description: "The unchanged V2 writer freezes callback-capable inputs and publishes bytes only while the full field vocabulary remains covered.");

            Add(entries, "network.technology-snapshot.codec-read-coverage",
                StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.TechnologySnapshotField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Progression/TechSnapshotCodec.cs",
                siteToken: "public static bool TryDecode(",
                fallbackToken: "if (!EnsureWireFieldCoverage())",
                description: "The V2 reader rejects a drifted technology schema before consuming input or publishing a decoded candidate.");

            Add(entries, "network.technology-snapshot.install-coverage",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.TechnologySnapshotField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Progression/TechSnapshotState.cs",
                siteToken: "public static bool TryInstall(",
                fallbackToken: "if (!TechSnapshotCodec.EnsureWireFieldCoverage())",
                description: "Publication performs the final schema fence after the last native character-resource callback, before assigning campaign roots.");

            Add(entries, "network.technology-snapshot.sender-sequence-coverage",
                StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.TechnologySnapshotField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Progression/TechSync.Snapshots.cs",
                siteToken: "public void SendLocalSnapshot(bool force)",
                fallbackToken: "!TechSnapshotCodec.EnsureWireFieldCoverage()) return;",
                description: "Periodic sequence reservation follows current-session and frozen-target checks plus full schema admission; legacy text events remain out of this boundary.");

            Add(entries, "network.technology-snapshot.receiver-baseline-coverage",
                StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.TechnologySnapshotField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Progression/TechSync.Snapshots.cs",
                siteToken: "internal bool TryCaptureReceiverBaseline(",
                fallbackToken: "!TechSnapshotCodec.EnsureWireFieldCoverage()) return false;",
                description: "Targeted offers reserve neither bytes nor sequence when schema or post-readiness target binding is refused.");

            Add(entries, "network.technology-snapshot.applied-cursor-coverage",
                StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.TechnologySnapshotField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Progression/TechSync.Snapshots.cs",
                siteToken: "private TechBaselineApplyResult ApplySnapshot(",
                fallbackToken: "bool covered = TechSnapshotCodec.EnsureWireFieldCoverage();",
                description: "Targeted applied/stale results recheck schema after readiness and final receiver/character readers; an already committed apply is not rolled back.");

            Add(entries, "network.worker-registry.capture-coverage",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.WorkerRegistryField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign, StateOwnershipKind.Derived },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/World/WorkerSync.cs",
                siteToken: "public static bool TryCreate(SavedWorkersList registry, out RegistryCapture capture)",
                fallbackToken: "!WorkerRegistryCodec.EnsureWireFieldCoverage()",
                description: "Native capture requires both exact immutable wire-record shapes, even for an empty worker list.");

            Add(entries, "network.worker-registry.currentness-coverage",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.WorkerRegistryField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign, StateOwnershipKind.Derived },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/World/WorkerSync.cs",
                siteToken: "public bool IsStillCurrent()",
                fallbackToken: "!WorkerRegistryCodec.EnsureWireFieldCoverage()",
                description: "Detached capture leases are revoked when either named entry fields or snapshot framing loses coverage.");

            Add(entries, "network.worker-registry.codec-write-coverage",
                StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.WorkerRegistryField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign, StateOwnershipKind.Derived },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/World/WorkerRegistryCodec.cs",
                siteToken: "public static bool TryEncode(",
                fallbackToken: "if (!EnsureWireFieldCoverage()",
                description: "The unchanged version-2 writer freezes callback-capable inputs and publishes bytes only while both exact worker record shapes remain covered.");

            Add(entries, "network.worker-registry.codec-read-coverage",
                StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.WorkerRegistryField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign, StateOwnershipKind.Derived },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/World/WorkerRegistryCodec.cs",
                siteToken: "public static bool TryDecode(",
                fallbackToken: "if (!EnsureWireFieldCoverage()",
                description: "The version-2 reader refuses schema drift before parsing and rechecks before publishing its immutable decoded candidate.");

            Add(entries, "network.worker-registry.install-coverage",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.WorkerRegistryField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign, StateOwnershipKind.Derived },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/World/WorkerSync.cs",
                siteToken: "private WorkerBaselineApplyResult ApplyRegistry(",
                fallbackToken: "!WorkerRegistryCodec.EnsureWireFieldCoverage()",
                description: "Detached worker reconstruction, ForceK callbacks, target readiness and final publication remain guarded by both wire-record shapes.");

            Add(entries, "network.worker-registry.sender-sequence-coverage",
                StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.WorkerRegistryField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign, StateOwnershipKind.Derived },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/World/WorkerSync.cs",
                siteToken: "private void LateUpdate()",
                fallbackToken: "!WorkerRegistryCodec.EnsureWireFieldCoverage()",
                description: "Periodic host refresh reserves no sequence or bytes while either worker record shape is refused.");

            Add(entries, "network.worker-registry.receiver-baseline-coverage",
                StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.WorkerRegistryField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign, StateOwnershipKind.Derived },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/World/WorkerSync.cs",
                siteToken: "internal bool TryCaptureReceiverBaseline(",
                fallbackToken: "!WorkerRegistryCodec.EnsureWireFieldCoverage()",
                description: "Targeted worker offers require both wire shapes after receiver readiness and before shared sequence reservation.");

            Add(entries, "network.worker-registry.applied-cursor-coverage",
                StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.WorkerRegistryField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign, StateOwnershipKind.Derived },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/World/WorkerSync.cs",
                siteToken: "private WorkerBaselineApplyResult ApplyRegistry(",
                fallbackToken: "!WorkerRegistryCodec.EnsureWireFieldCoverage()",
                description: "Applied and stale target outcomes are refused if readiness or final baseline checks revoke exact worker wire coverage.");

            Add(entries, "network.quest-snapshot.capture-coverage",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.QuestSnapshotField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign, StateOwnershipKind.ContextualSplit },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Progression/QuestSnapshotState.cs",
                siteToken: "public static bool TryCapture(uint sequence, out QuestSnapshotState capture)",
                fallbackToken: "!QuestMessageCodec.EnsureWireFieldCoverage()",
                description: "Native full-quest capture requires all four immutable quest wire records, including when all captured lists are empty.");

            Add(entries, "network.quest-snapshot.currentness-coverage",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.QuestSnapshotField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign, StateOwnershipKind.ContextualSplit },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Progression/QuestSnapshotState.cs",
                siteToken: "public bool IsStillCurrent()",
                fallbackToken: "!QuestMessageCodec.EnsureWireFieldCoverage() || !IsLifetimeCurrent()",
                description: "Detached captures and their historical lifetime evidence expire when any exact quest record loses coverage.");

            Add(entries, "network.quest-snapshot.preparation-coverage",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.QuestSnapshotField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign, StateOwnershipKind.ContextualSplit },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Progression/QuestSnapshotState.cs",
                siteToken: "public bool TryPrepareDefinitions(QuestSnapshot incoming, out QuestDefinition[] definitions)",
                fallbackToken: "!QuestMessageCodec.EnsureWireFieldCoverage() || incoming == null",
                description: "Definition lookup callbacks cannot advance quest reconstruction after the wire schema has been revoked.");

            Add(entries, "network.quest-snapshot.codec-write-coverage",
                StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.QuestSnapshotField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign, StateOwnershipKind.ContextualSplit },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Progression/QuestSnapshotCodec.cs",
                siteToken: "public static bool TryEncode(QuestSnapshot snapshot, out byte[] payload)",
                fallbackToken: "if (!EnsureWireFieldCoverage()) return false;",
                description: "The unchanged V1 writer refuses before reading or publishing an empty or populated frame when any record shape drifts.");

            Add(entries, "network.quest-snapshot.codec-read-coverage",
                StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.QuestSnapshotField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign, StateOwnershipKind.ContextualSplit },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Progression/QuestSnapshotCodec.cs",
                siteToken: "public static bool TryDecode(byte[] payload, out QuestSnapshot snapshot)",
                fallbackToken: "if (!EnsureWireFieldCoverage() || payload == null",
                description: "The unchanged V1 reader refuses before parsing or publishing an empty or populated frame when any record shape drifts.");

            Add(entries, "network.quest-snapshot.periodic-sequence-coverage",
                StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.QuestSnapshotField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign, StateOwnershipKind.ContextualSplit },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Progression/QuestSync.Snapshots.cs",
                siteToken: "protected override byte[] CaptureSnapshot(out string fingerprint)",
                fallbackToken: "!QuestMessageCodec.EnsureWireFieldCoverage() ||\n                    !context.Sequences.TryReserve(sequence)",
                description: "Periodic full quest bytes and shared sequence reservation require current schema and capture evidence.");

            Add(entries, "network.quest-snapshot.targeted-sequence-coverage",
                StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.QuestSnapshotField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign, StateOwnershipKind.ContextualSplit },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Progression/QuestSync.Baselines.cs",
                siteToken: "internal bool TryCaptureReceiverBaseline(Func<bool> isStillReady, out byte[] payload)",
                fallbackToken: "!QuestMessageCodec.EnsureWireFieldCoverage() ||\n                    !context.Sequences.TryReserve(sequence)",
                description: "Targeted quest offers preserve the shared full/event cursor and reserve it only after readiness plus all four record guards.");

            Add(entries, "network.quest-snapshot.prepared-install-coverage",
                StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.QuestSnapshotField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign, StateOwnershipKind.ContextualSplit },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Progression/QuestSync.Snapshots.cs",
                siteToken: "private QuestBaselineApplyResult ApplyFullSnapshot(QuestMessage message, CSteamID sender, Func<bool> isStillReady)",
                fallbackToken: "!QuestMessageCodec.EnsureWireFieldCoverage() ||\n                    !context.Sequences.CanAccept(sender.m_SteamID, incoming.Sequence)",
                description: "Detached native constructors, task/catalog callbacks, readiness and final target checks cannot reach cursor consumption or list publication after schema revocation.");

            Add(entries, "network.quest-snapshot.stale-result-coverage",
                StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.QuestSnapshotField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign, StateOwnershipKind.ContextualSplit },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Progression/QuestSync.Snapshots.cs",
                siteToken: "private QuestBaselineApplyResult ApplyFullSnapshot(QuestMessage message, CSteamID sender, Func<bool> isStillReady)",
                fallbackToken: "return QuestMessageCodec.EnsureWireFieldCoverage() && context.IsCurrent() && native.IsStillCurrent()",
                description: "A stale targeted result is emitted only while readiness, session, native lifetime and all four exact quest record shapes remain current.");

            Add(entries, "network.quest-snapshot.applied-lifetime-coverage",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.QuestSnapshotField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign, StateOwnershipKind.ContextualSplit },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Progression/QuestSync.Snapshots.cs",
                siteToken: "return published && QuestMessageCodec.EnsureWireFieldCoverage() &&",
                fallbackToken: "return published && QuestMessageCodec.EnsureWireFieldCoverage() &&",
                description: "Applied evidence is returned only while all exact quest wire shapes and the targeted owner lifetime remain current.");

            Add(entries, "network.quest-snapshot.receiver-lifetime-coverage",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.QuestSnapshotField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign, StateOwnershipKind.ContextualSplit },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Progression/QuestSync.Baselines.cs",
                siteToken: "internal bool IsCurrent() => QuestMessageCodec.EnsureWireFieldCoverage()",
                fallbackToken: "internal bool IsCurrent() => QuestMessageCodec.EnsureWireFieldCoverage()",
                description: "Receiver baseline lifetime evidence is revoked when any quest snapshot record loses exact coverage.");

            Add(entries, "network.quest-message.codec-write-schema",
                StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.QuestSnapshotField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Derived, StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Progression/QuestMessageCodec.cs",
                siteToken: "public static bool TryEncode(",
                fallbackToken: "if (!EnsureWireFieldCoverage() || lobbyId == 0",
                description: "GQST v1 publication requires exact outer-record, event-union and full-snapshot wire shapes; its opaque byte envelope grants no campaign authority.");

            Add(entries, "network.quest-message.codec-read-schema",
                StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.QuestSnapshotField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Derived, StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Progression/QuestMessageCodec.cs",
                siteToken: "public static bool TryDecode(byte[] payload, out QuestMessage result)",
                fallbackToken: "if (!EnsureWireFieldCoverage() || payload == null",
                description: "GQST v1 decode refuses exact record drift before parsing or publishing a detached envelope candidate.");

            Add(entries, "network.quest-message.copy-schema",
                StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.QuestSnapshotField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Progression/QuestMessageCodec.cs",
                siteToken: "public byte[] CopyPayload()",
                fallbackToken: "QuestMessageCodec.EnsureWireFieldCoverage()",
                description: "The immutable envelope exposes a defensive body copy only while the complete GQST record family remains covered.");

            Add(entries, "network.quest-event.codec-write-schema",
                StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.QuestSnapshotField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Progression/QuestEventCodec.cs",
                siteToken: "public static bool TryEncode(byte subtype, uint sequence,",
                fallbackToken: "if (!EnsureWireFieldCoverage() || subtype < 1",
                description: "Each direct-origin event is published only when all five event variants match the pinned immutable body union, including subtype-conditional fields.");

            Add(entries, "network.quest-event.codec-read-schema",
                StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.QuestSnapshotField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Progression/QuestEventCodec.cs",
                siteToken: "public static bool TryDecode(byte[] payload, out QuestEvent result)",
                fallbackToken: "if (!EnsureWireFieldCoverage() || payload == null",
                description: "Event decode refuses the complete body union drift before parsing or exposing detached event facts.");

            Add(entries, "network.quest-message.transport-send-schema",
                StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.QuestSnapshotField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Derived, StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.QuestSnapshots.cs",
                siteToken: "private bool BroadcastQuestMessage(byte[] payload, Func<bool> isStillCurrent, bool fullSnapshot)",
                fallbackToken: "if (dispatchingQuestMessage || !QuestMessageCodec.EnsureWireFieldCoverage()",
                description: "Transport send rechecks both schema families after live session/roster and caller callbacks, including the full-snapshot queue's final predicate and direct event broadcast.");

            Add(entries, "network.quest-message.transport-receive-schema",
                StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.QuestSnapshotField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Derived, StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.QuestSnapshots.cs",
                siteToken: "private void HandleQuestSyncMessage(CSteamID sender, ref MsgReader reader)",
                fallbackToken: "if (receivingQuestMessage || !QuestMessageCodec.EnsureWireFieldCoverage()",
                description: "Receive schema preflight precedes raw-body allocation and post-auth/fanout checks precede each subscriber clone and callback.");

            Add(entries, "network.quest-message.context-sequence-schema",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.QuestSnapshotField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Derived, StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Progression/QuestSync.Snapshots.cs",
                siteToken: "private bool TryCaptureQuestContext(bool host, out QuestSnapshotContext context)",
                fallbackToken: "if (!QuestMessageCodec.EnsureWireFieldCoverage() || context.Transport == null",
                description: "Session changes reset and reserve the shared full/event sequence only after all three quest wire schemas and the current context are revalidated.");

            Add(entries, "network.quest-event.context-sink-schema",
                StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.QuestSnapshotField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign, StateOwnershipKind.Derived },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Progression/QuestSync.Events.cs",
                siteToken: "private void HandleQuestEvent(QuestMessage message, CSteamID sender)",
                fallbackToken: "if (!QuestMessageCodec.EnsureWireFieldCoverage() || handlingFullSnapshot",
                description: "Decoded events consume the ordinary per-origin sequence before one-shot callbacks, then carry a passive session/native-target proof around later native, catalog, side-effect and logger writes.");

            Add(entries, "network.quest-event.native-write-continuation",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.QuestSnapshotField },
                new[] { StateOwnershipKind.Campaign, StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Progression/QuestSync.cs",
                siteToken: "private void HandleTaskState(QuestEvent incoming, CSteamID senderID,",
                fallbackToken: "!continuation.IsCurrentAfterCallback() || !continuation.Target.ContainsNpc(npc, npcId, npcTasks)",
                description: "Typed event sinks retain the original NPC row and task-list identities across callback-capable operations; a native event already executed is not rolled back or retried.");

            Add(entries, "network.dungeon-snapshot.capture-coverage",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.DungeonSnapshotField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign,
                        StateOwnershipKind.ContextualSplit, StateOwnershipKind.Derived },
                StateBoundaryFallback.RejectAndReport, recurses: true,
                file: "Multiplayer/Progression/DungeonRegistryState.cs",
                siteToken: "internal static bool TryCapture(GameSave save, out DungeonRegistryCapture capture)",
                fallbackToken: "if (!DungeonSnapshotCodec.EnsureWireFieldCoverage() || save == null ||",
                description: "Native full-registry capture requires every exact object, floor and registry record shape, including for empty registries.");

            Add(entries, "network.dungeon-snapshot.currentness-coverage",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.DungeonSnapshotField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign,
                        StateOwnershipKind.ContextualSplit, StateOwnershipKind.Derived },
                StateBoundaryFallback.RejectAndReport, recurses: true,
                file: "Multiplayer/Progression/DungeonRegistryState.cs",
                siteToken: "internal static bool IsCurrent(GameSave save, SavedDungeonsList registry,",
                fallbackToken: "if (!DungeonSnapshotCodec.EnsureWireFieldCoverage() ||",
                description: "Detached source receipts become stale when any nested dungeon wire record loses exact coverage.");

            Add(entries, "network.dungeon-snapshot.materialization-coverage",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.DungeonSnapshotField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign,
                        StateOwnershipKind.ContextualSplit, StateOwnershipKind.Derived },
                StateBoundaryFallback.RejectAndReport, recurses: true,
                file: "Multiplayer/Progression/DungeonRegistryState.cs",
                siteToken: "internal static bool TryMaterialize(DungeonRegistrySnapshot snapshot, out SavedDungeonsList registry,",
                fallbackToken: "if (!DungeonSnapshotCodec.EnsureWireFieldCoverage() || snapshot == null ||",
                description: "Detached native reconstruction refuses shape drift and fences each constructor and the MobAlive setter before later native writes.");

            Add(entries, "network.dungeon-snapshot.prepared-receipt-coverage",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.DungeonSnapshotField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign,
                        StateOwnershipKind.ContextualSplit, StateOwnershipKind.Derived },
                StateBoundaryFallback.RejectAndReport, recurses: true,
                file: "Multiplayer/Progression/DungeonRegistryState.cs",
                siteToken: "internal bool IsStillCurrent()",
                fallbackToken: "if (!DungeonSnapshotCodec.EnsureWireFieldCoverage() ||",
                description: "Prepared registry receipts cannot certify a materialized candidate after any wire-record shape is refused.");

            Add(entries, "network.dungeon-snapshot.codec-write-coverage",
                StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.DungeonSnapshotField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign,
                        StateOwnershipKind.ContextualSplit, StateOwnershipKind.Derived },
                StateBoundaryFallback.RejectAndReport, recurses: true,
                file: "Multiplayer/Progression/DungeonSnapshotCodec.cs",
                siteToken: "public static bool TryEncode(ulong lobby, ulong host, ulong epoch, ulong sequence,",
                fallbackToken: "if (!EnsureWireFieldCoverage() || lobby == 0 ||",
                description: "The unchanged GDNG V2 writer refuses every empty or populated registry unless all three immutable record shapes remain exact.");

            Add(entries, "network.dungeon-snapshot.codec-read-coverage",
                StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.DungeonSnapshotField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign,
                        StateOwnershipKind.ContextualSplit, StateOwnershipKind.Derived },
                StateBoundaryFallback.RejectAndReport, recurses: true,
                file: "Multiplayer/Progression/DungeonSnapshotCodec.cs",
                siteToken: "public static bool TryDecode(byte[] payload, ulong expectedLobby,",
                fallbackToken: "if (!EnsureWireFieldCoverage() || payload == null",
                description: "The unchanged GDNG V2 reader rejects drift before consuming or publishing an empty or populated registry candidate.");

            Add(entries, "network.dungeon-snapshot.periodic-sequence-coverage",
                StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.DungeonSnapshotField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign,
                        StateOwnershipKind.ContextualSplit, StateOwnershipKind.Derived },
                StateBoundaryFallback.RejectAndReport, recurses: true,
                file: "Multiplayer/Progression/DungeonSync.cs",
                siteToken: "private void LateUpdate()",
                fallbackToken: "if (!DungeonSnapshotCodec.EnsureWireFieldCoverage() || !IsSyncEnabled || !IsOnline ||",
                description: "Periodic host capture preserves dirty state and does not reserve a sequence when one of the three wire schemas is refused.");

            Add(entries, "network.dungeon-snapshot.pending-enqueue-coverage",
                StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.DungeonSnapshotField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign,
                        StateOwnershipKind.ContextualSplit, StateOwnershipKind.Derived },
                StateBoundaryFallback.RejectAndReport, recurses: true,
                file: "Multiplayer/Progression/DungeonSync.cs",
                siteToken: "private void OnDungeonSyncReceived(CSteamID sender, byte[] payload)",
                fallbackToken: "if (!MainGame.game_started || applyingRegistry ||\n                !DungeonSnapshotCodec.EnsureWireFieldCoverage()) return;",
                description: "An incoming candidate cannot displace an existing pending snapshot or reset sequence state while any wire shape is refused.");

            Add(entries, "network.dungeon-snapshot.deferred-install-coverage",
                StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.DungeonSnapshotField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign,
                        StateOwnershipKind.ContextualSplit, StateOwnershipKind.Derived },
                StateBoundaryFallback.RejectAndReport, recurses: true,
                file: "Multiplayer/Progression/DungeonSync.cs",
                siteToken: "private void TryApplyPending()",
                fallbackToken: "if (applyingRegistry || pending == null || GlobalRemoteApplyActive ||",
                description: "Deferred full-registry publication retains a valid pending offer and leaves save values, applied cursor and story projection untouched on schema refusal.");

            Add(entries, "network.dungeon-snapshot.receiver-baseline-coverage",
                StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.DungeonSnapshotField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign,
                        StateOwnershipKind.ContextualSplit, StateOwnershipKind.Derived },
                StateBoundaryFallback.RejectAndReport, recurses: true,
                file: "Multiplayer/Progression/DungeonSync.Baselines.cs",
                siteToken: "internal bool TryCaptureReceiverBaseline(Func<bool> isStillReady, out byte[] payload)",
                fallbackToken: "if (!DungeonSnapshotCodec.EnsureWireFieldCoverage() || isStillReady == null ||",
                description: "Targeted dungeon offers reserve neither bytes nor a shared sequence after readiness or capture callbacks revoke a wire shape.");

            Add(entries, "network.dungeon-snapshot.baseline-apply-coverage",
                StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.DungeonSnapshotField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign,
                        StateOwnershipKind.ContextualSplit, StateOwnershipKind.Derived },
                StateBoundaryFallback.RejectAndReport, recurses: true,
                file: "Multiplayer/Progression/DungeonSync.Baselines.cs",
                siteToken: "internal DungeonBaselineApplyResult TryApplyReceiverBaseline(CSteamID sender, byte[] payload,",
                fallbackToken: "if (!DungeonSnapshotCodec.EnsureWireFieldCoverage() || isStillReady == null || payload == null ||",
                description: "Applied or stale baseline outcomes require all three wire schemas after authentication/readiness callbacks and before cursor or publication changes.");

            Add(entries, "network.dungeon-snapshot.baseline-lifetime-coverage",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.DungeonSnapshotField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign,
                        StateOwnershipKind.ContextualSplit, StateOwnershipKind.Derived },
                StateBoundaryFallback.RejectAndReport, recurses: true,
                file: "Multiplayer/Progression/DungeonSync.Baselines.cs",
                siteToken: "internal bool IsCurrent(DungeonSync owner) =>",
                fallbackToken: "DungeonSnapshotCodec.EnsureWireFieldCoverage() &&",
                description: "Historical baseline lifetime evidence expires when a dungeon object, floor or registry record shape is refused.");

            Add(entries, "network.dungeon-snapshot.story-projection-coverage",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.DungeonSnapshotField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign,
                        StateOwnershipKind.ContextualSplit, StateOwnershipKind.Derived },
                StateBoundaryFallback.RejectAndReport, recurses: true,
                file: "Multiplayer/Progression/DungeonSync.StoryCompletion.cs",
                siteToken: "internal bool TryReadStoryCompletion(GameSave expectedSave,",
                fallbackToken: "if (!DungeonSnapshotCodec.EnsureWireFieldCoverage())",
                description: "Guest story reads use only the installed immutable authenticated projection while its exact dungeon wire schema remains covered.");

            Add(entries, "network.zone-nav-snapshot.codec-write-schema",
                StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.ZoneNavSnapshotField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign, StateOwnershipKind.ContextualSplit },
                StateBoundaryFallback.RejectAndReport, recurses: true,
                file: "Multiplayer/World/ZoneNavSnapshotCodec.cs",
                siteToken: "public static bool TryEncode(ZoneNavSnapshot snapshot, out byte[] payload)",
                fallbackToken: "if (!EnsureWireFieldCoverage()) return false;",
                description: "The unchanged compressed v3 writer refuses when any root, GDPoint or WorldZone record shape is unavailable.");

            Add(entries, "network.zone-nav-snapshot.codec-read-schema",
                StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.ZoneNavSnapshotField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign, StateOwnershipKind.ContextualSplit },
                StateBoundaryFallback.RejectAndReport, recurses: true,
                file: "Multiplayer/World/ZoneNavSnapshotCodec.cs",
                siteToken: "public static bool TryDecode(byte[] payload, out ZoneNavSnapshot snapshot)",
                fallbackToken: "if (!EnsureWireFieldCoverage()) return false;",
                description: "The v3 reader refuses before decoding or publishing a candidate if a root or nested record is not covered.");

            Add(entries, "authority.zone-nav-snapshot.native-capture-schema",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.ZoneNavSnapshotField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign, StateOwnershipKind.ContextualSplit },
                StateBoundaryFallback.RejectAndReport, recurses: true,
                file: "Multiplayer/World/ZoneNavSnapshotState.cs",
                siteToken: "public static bool TryCapture(uint sequence, out ZoneNavSnapshotState state, out string failure)",
                fallbackToken: "if (!ZoneNavSnapshotCodec.EnsureWireFieldCoverage())",
                description: "Native capture admits the complete immutable root/child contract before reading exact current owners and checks again after capture callbacks and child construction.");

            Add(entries, "authority.zone-nav-snapshot.prepare-schema",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.ZoneNavSnapshotField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign, StateOwnershipKind.ContextualSplit },
                StateBoundaryFallback.RejectAndReport, recurses: true,
                file: "Multiplayer/World/ZoneNavSnapshotState.cs",
                siteToken: "public bool TryPrepare(ZoneNavSnapshot incoming, out ZoneNavSnapshotPlan plan)",
                fallbackToken: "if (!ZoneNavSnapshotCodec.EnsureWireFieldCoverage() || incoming == null ||",
                description: "Detached preparation validates captured native owners, known-zone target, point identities and WorldZone targets before sequence admission or publication; authenticated session checks remain at the enclosing receiver/context boundary.");

            Add(entries, "authority.zone-nav-snapshot.projection-continuation-schema",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.ZoneNavSnapshotField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign, StateOwnershipKind.ContextualSplit },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: true,
                file: "Multiplayer/World/ZoneNavSnapshotProjection.cs",
                siteToken: "public bool IsCurrent()",
                fallbackToken: "if (!valid || !ZoneNavSnapshotCodec.EnsureWireFieldCoverage()) return false;",
                description: "Passive continuation checks refuse schema loss after existing native callbacks; prior native effects are not rolled back and this is not a complete navigation receipt.");

            Add(entries, "network.zone-nav-snapshot.capture-sequence-schema",
                StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.ZoneNavSnapshotField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign, StateOwnershipKind.ContextualSplit },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: true,
                file: "Multiplayer/World/ZoneNavSync.Snapshots.cs",
                siteToken: "protected override byte[] CaptureSnapshot(out string fingerprint)",
                fallbackToken: "!ZoneNavMessageCodec.EnsureWireFieldCoverage(0))",
                description: "The host capture checks the complete record set before native reads and after authenticated-session callbacks before reserving its shared sequence or retaining a send proof.");

            Add(entries, "network.zone-nav-snapshot.transport-send-schema",
                StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.ZoneNavSnapshotField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign, StateOwnershipKind.ContextualSplit },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: true,
                file: "Network/Steam/SteamP2PManager.ZoneNavSnapshots.cs",
                siteToken: "public bool BroadcastZoneNavSnapshot(byte[] payload, Func<bool> isStillCurrent)",
                fallbackToken: "!ZoneNavMessageCodec.EnsureWireFieldCoverage(0) ||",
                description: "Subtype-zero queue publication rechecks the message envelope plus full-snapshot records around exact lobby/session recipients, caller proofs and queue callbacks; event subtypes remain independently composed.");

            Add(entries, "network.zone-nav-snapshot.transport-receive-schema",
                StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.ZoneNavSnapshotField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign, StateOwnershipKind.ContextualSplit },
                StateBoundaryFallback.RejectAndReport, recurses: true,
                file: "Network/Steam/SteamP2PManager.ZoneNavSnapshots.cs",
                siteToken: "private bool IsZoneNavMessageCurrent(CSteamID sender, ZoneNavMessage message, ActorOperationSessionBinding session,",
                fallbackToken: "message != null && ZoneNavMessageCodec.EnsureWireFieldCoverage(message.Subtype) &&",
                description: "Authenticated receive composes the message envelope with the subtype-zero snapshot child or the independent event record, rechecking actor/session and sender after callbacks before dispatch.");

            Add(entries, "network.zone-nav-snapshot.baseline-capture-schema",
                StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.ZoneNavSnapshotField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign, StateOwnershipKind.ContextualSplit },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: true,
                file: "Multiplayer/World/ZoneNavSync.Baselines.cs",
                siteToken: "internal bool TryCaptureReceiverBaseline(Func<bool> isStillReady, out byte[] payload)",
                fallbackToken: "!ZoneNavMessageCodec.EnsureWireFieldCoverage(0))",
                description: "A targeted initial-baseline offer retains its existing sequence and receipt behavior when readiness or record-schema checks refuse capture.");

            Add(entries, "network.zone-nav-snapshot.baseline-apply-schema",
                StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.ZoneNavSnapshotField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign, StateOwnershipKind.ContextualSplit },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: true,
                file: "Multiplayer/World/ZoneNavSync.Baselines.cs",
                siteToken: "internal ZoneNavBaselineApplyResult ApplyReceiverBaseline(byte[] payload, CSteamID sender, Func<bool> isStillReady)",
                fallbackToken: "if (isStillReady == null || !ZoneNavMessageCodec.EnsureWireFieldCoverage(0) ||",
                description: "Targeted admission rechecks record coverage and authenticated readiness before applying or advancing baseline receipts; native callback effects are not atomic.");

            Add(entries, "authority.zone-nav-snapshot.lock-owner-schema",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.ZoneNavSnapshotField, StateOwnershipSurface.PlayerGameResParameter },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Ownership/StateFieldManifest.ZoneNavSnapshotWireVocabulary.cs",
                siteToken: "internal static StateFieldDiagnostic[] ValidateManifest(string payloadId, IList<StateFieldRule> rules)",
                fallbackToken: "native navigation lock parameter is no longer session-owned",
                description: "The two exact teleport lock keys remain session-runtime compatibility state, never campaign save fields or part of baseline acknowledgement.");

            Add(entries, "authority.zone-nav-event.lock-owner-schema",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.ZoneNavEventField, StateOwnershipSurface.PlayerGameResParameter },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Ownership/StateFieldManifest.ZoneNavMessageWireVocabulary.cs",
                siteToken: "internal static StateFieldDiagnostic[] ValidateManifest(string payloadId, IList<StateFieldRule> rules)",
                fallbackToken: "native navigation teleport-lock parameters are no longer session-owned",
                description: "Only the exact subtype-4 lock keys are corroborated as session-runtime parameters; this classification does not grant operation authority.");

            Add(entries, "network.zone-nav-message.codec-write-schema",
                StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.ZoneNavMessageField, StateOwnershipSurface.ZoneNavSnapshotField, StateOwnershipSurface.ZoneNavEventField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign, StateOwnershipKind.ContextualSplit, StateOwnershipKind.Derived },
                StateBoundaryFallback.RejectAndReport, recurses: true,
                file: "Multiplayer/World/ZoneNavMessageCodec.cs",
                siteToken: "public static bool TryEncode(ulong lobbyId, ulong hostId, ulong epoch, ulong actorId,",
                fallbackToken: "if (!ZoneNavMessage.EnsureRecordTypeCoverage() ||",
                description: "GZNV v1 envelope capture rejects record-shape drift before body inspection or encoding; body subtype composes only its own snapshot or event schema.");

            Add(entries, "network.zone-nav-message.codec-read-schema",
                StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.ZoneNavMessageField, StateOwnershipSurface.ZoneNavSnapshotField, StateOwnershipSurface.ZoneNavEventField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign, StateOwnershipKind.ContextualSplit, StateOwnershipKind.Derived },
                StateBoundaryFallback.RejectAndReport, recurses: true,
                file: "Multiplayer/World/ZoneNavMessageCodec.cs",
                siteToken: "public static bool TryDecode(byte[] payload, out ZoneNavMessage result)",
                fallbackToken: "if (!ZoneNavMessage.EnsureRecordTypeCoverage() || payload == null",
                description: "Envelope parsing refuses its immutable scope shape, then body dispatch admits snapshot subtype zero or event subtypes one through five without cross-child borrowing.");

            Add(entries, "network.zone-nav-event.codec-write-schema",
                StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.ZoneNavEventField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/World/ZoneNavEventCodec.cs",
                siteToken: "public static bool TryEncode(byte subtype, uint sequence, string id, bool enabled,",
                fallbackToken: "if (!EnsureWireFieldCoverage() || subtype < 1 || subtype > 6)",
                description: "The v3 event writer rejects any drift across all six variant shapes and their conditional fields.");

            Add(entries, "network.zone-nav-event.codec-read-schema",
                StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.ZoneNavEventField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/World/ZoneNavEventCodec.cs",
                siteToken: "public static bool TryDecode(byte[] payload, out ZoneNavEvent result)",
                fallbackToken: "if (!EnsureWireFieldCoverage() || payload == null",
                description: "Standalone event decode checks only the exact event record; enclosing GZNV validation independently composes its envelope.");

            Add(entries, "network.zone-nav-event.sequence-reservation-schema",
                StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.ZoneNavMessageField, StateOwnershipSurface.ZoneNavEventField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Multiplayer/World/ZoneNavSync.Events.cs",
                siteToken: "private void SendZoneEvent(byte subtype, string id, bool enabled = false,",
                fallbackToken: "!ZoneNavMessageCodec.EnsureWireFieldCoverage(subtype)) return;",
                description: "Local event capture requires the composed envelope/event schema before sequence reservation and rechecks passive context after existing caller proofs.");

            Add(entries, "network.zone-nav-event.transport-append-schema",
                StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.ZoneNavMessageField, StateOwnershipSurface.ZoneNavEventField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.ZoneNavSnapshots.cs",
                siteToken: "public bool BroadcastZoneNavSync(byte[] payload, Func<bool> isStillCurrent,",
                fallbackToken: "!ZoneNavMessageCodec.EnsureWireFieldCoverage(message.Subtype)",
                description: "A new historical event is appended only after exact message/event admission survives live roster and caller callbacks; the separate retained-head drain gate preserves ordering while schema is unavailable.");

            Add(entries, "network.zone-nav-event.outbox-drain-schema",
                StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.ZoneNavMessageField, StateOwnershipSurface.ZoneNavEventField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.ZoneNavSnapshots.cs",
                siteToken: "private bool TryDrainZoneNavEvent(ZoneNavEventOutbox.Entry entry,",
                fallbackToken: "bool SchemaCurrent() => ZoneNavMessageCodec.EnsureWireFieldCoverage(1);",
                description: "A previously admitted FIFO head retains its exact bytes and ordering barrier during schema refusal; new reliable queue ownership resumes only after the callback-adjacent composed record check, while stale lifetime cleanup remains independent.");

            Add(entries, "network.zone-nav-event.receive-continuation-schema",
                StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.ZoneNavMessageField, StateOwnershipSurface.ZoneNavEventField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Multiplayer/World/ZoneNavSync.Events.cs",
                siteToken: "private void HandleZoneEvent(CSteamID sender, ZoneNavMessage message)",
                fallbackToken: "!ZoneNavEventCodec.EnsureWireFieldCoverage() ||",
                description: "Incoming event admission rechecks the composed envelope/event schema after existing target and session callbacks before its shared sequence fence and around later native continuations.");

            Add(entries, "network.player-trade-wire-header.codec-read-schema",
                StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.PlayerTradeWireHeaderField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Gameplay/PlayerTradeWireCodec.cs",
                siteToken: "public static bool TryDecode(",
                fallbackToken: "if (!EnsureWireFieldCoverage() || header == null",
                description: "The fixed GTRD v1 header reader refuses a changed framing record before consuming header bytes; it does not authenticate or authorize a trade body.");

            Add(entries, "network.player-trade-wire-header.codec-write-schema",
                StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.PlayerTradeWireHeaderField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Gameplay/PlayerTradeWireCodec.cs",
                siteToken: "public static bool TryEncode(",
                fallbackToken: "if (!EnsureWireFieldCoverage() || lobbyId == 0",
                description: "The unchanged GTRD v1 framing writer refuses the exact header record shape before encoding its fixed-width session namespace.");

            Add(entries, "network.player-trade-manager.dispatch-schema",
                StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.PlayerTradeWireHeaderField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Multiplayer/Gameplay/PlayerTradeManager.cs",
                siteToken: "private void DispatchTradeMessage(",
                fallbackToken: "if (!PlayerTradeWireCodec.EnsureWireFieldCoverage() || reader.Op != Op.PlayerTrade ||",
                description: "The dispatcher checks the pinned header shape and rechecks it after authenticated session and sender admission before selecting a phase handler.");

            // WP-5c: receive lanes whose real sender, host or roster check runs
            // before the first write. Each row cites a guard token that exists
            // in its own file. Forwarders (the first three and the trade entry)
            // add no check of their own; their row cites the callee's admission.
            Add(entries, "network.player-movement.position-dispatch", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.PlayerMovementField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Derived },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.Movement.cs",
                siteToken: "private void HandlePositionMessage(",
                fallbackToken: "sender.m_SteamID != sample.ActorSteamId",
                description: "Position opcode forwards to the movement receive floor, which requires the sender to be the sample's actor and a current recipient before any retained write.");

            Add(entries, "network.player-movement.state-dispatch", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.PlayerMovementField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Derived },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.Movement.cs",
                siteToken: "private void HandlePlayerStateMessage(",
                fallbackToken: "sender.m_SteamID != sample.ActorSteamId",
                description: "Player-state opcode forwards to the same movement receive floor and sender-to-actor check as position.");

            Add(entries, "network.player-movement.animation-dispatch", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.PlayerMovementField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Derived },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.Movement.cs",
                siteToken: "private void HandlePlayerAnimationMessage(",
                fallbackToken: "sender.m_SteamID != sample.ActorSteamId",
                description: "Animation opcode forwards to the same movement receive floor and sender-to-actor check as position.");

            // The guest presentation lane (opcode 138): a client's own pose, carried item and area facts, sent straight
            // to the other clients. It writes only the presentation of the avatar of the sender, never campaign state,
            // so it shares the movement surface: sender-authored session runtime state with a per-origin floor.
            Add(entries, "network.guest-presentation.dispatch", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.PlayerMovementField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Derived },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.GuestPresentation.cs",
                siteToken: "private void HandleGuestPresentationMessage(",
                fallbackToken: "reader.Remaining > GuestPresentationFrame.MaxBodyBytes",
                description: "The guest presentation opcode hands its body, bounded to the frame's size, to one subscriber and decides nothing: the role, the sender, the epoch, the nonce and the floor are the receiver's.");

            Add(entries, "network.guest-presentation.subscriber", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.PlayerMovementField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Derived },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Players/PlayerParitySync.GuestPresentation.cs",
                siteToken: "private void OnGuestPresentationReceived(",
                fallbackToken: "onlineCoop.IsHost",
                description: "The only subscriber takes the lane while the sync is enabled, on a client and from the transport it subscribed to, and passes the live transport answers and the action receipts to the receiver.");

            Add(entries, "network.guest-presentation.frame-decode", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.PlayerMovementField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Derived },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Players/GuestPresentationFrame.cs",
                siteToken: "internal static bool TryDecode(",
                fallbackToken: "stream.Position != stream.Length",
                description: "One exact body: the version, the non-zero origin, epoch, nonce and sequence, a valid pose stamp, bounded values and strict UTF-8 text, the overhead flag agreeing with its item, and nothing after the last field.");

            Add(entries, "authority.guest-presentation.receive-admission", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.PlayerMovementField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Derived },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Players/GuestPresentationReceiver.cs",
                siteToken: "internal GuestPresentationOutcome Receive(",
                fallbackToken: "frame.Origin != senderSteamId",
                description: "A client takes a frame only from an admitted remote member that is not the host, whose body names that member, on the bound session's epoch and the sender's current transport nonce; the session, the member and the nonce are proved again after the avatar is captured and before anything is committed.");

            Add(entries, "authority.guest-presentation.sequence-floor", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.PlayerMovementField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Derived },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Players/GuestPresentationReceiver.cs",
                siteToken: "private GuestPresentationOutcome CheckFloor(",
                fallbackToken: "frame.Sequence <= floor.Sequence",
                description: "A frame must be above its origin's floor under the same transport nonce, a new nonce starts the order again, and a full table refuses a new origin; the floor moves before the avatar is touched, so a frame that fails to apply is never replayed.");

            Add(entries, "network.dungeon-sync.transport-receive", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.DungeonSnapshotField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.cs",
                siteToken: "private void HandleDungeonSyncMessage(",
                fallbackToken: "DungeonSync.Instance?.CanReceiveFrom(senderID) != true",
                description: "Dungeon snapshots reach the subscriber only from the exact current host of a client session, with the sender a current lobby member.");

            Add(entries, "network.time-sync.receive-host-sender", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.TimeSyncClockField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Environment/GameTimeSync.Clock.cs",
                siteToken: "private void OnTimeSyncReceived(",
                fallbackToken: "(expectedHost.HasValue && owner != expectedHost.Value)",
                description: "A clock sample is adopted only when the lobby owner equals the sender and the retained client binding is current.");

            Add(entries, "network.game-load.state-receiver-ready-receive", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.StateBaselineEnvelope },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.StateReadiness.cs",
                siteToken: "private void HandleStateReceiverReadyMessage(",
                fallbackToken: "IsCurrentStateReceiverSender(sender, record, session)",
                description: "A ready record is dispatched only when the sender is the record's actor, a current validated lobby member, and the retained host session matches.");

            Add(entries, "network.world-entry.remote-ready-receive", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.WorldEntryReadyFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Session/GameLoadSync.WorldEntry.cs",
                siteToken: "private void OnRemotePlayerReady(",
                fallbackToken: "!worldEntryRoster.Contains(playerID)",
                description: "A remote ready is recorded only for a player in the accepted world-entry roster and the exact load attempt.");

            Add(entries, "network.world-entry.barrier-receive", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.WorldEntryBarrierFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Session/GameLoadSync.WorldEntry.cs",
                siteToken: "private void OnWorldEntryBarrier(",
                fallbackToken: "!worldEntryRoster.Contains(senderID) || senderID == worldEntryLocal",
                description: "A barrier report is applied only from a roster member other than the local player, for the exact accepted load attempt.");

            Add(entries, "network.player-trade-manager.network-receive", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.PlayerTradeWireHeaderField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Multiplayer/Gameplay/PlayerTradeManager.cs",
                siteToken: "public void HandleNetworkMessage(",
                fallbackToken: "PlayerTradeWireCodec.IsAdmitted(header,",
                description: "Trade frames reach a phase handler only after the header is admitted against the current session, host, epoch and sender lobby membership.");

            Add(entries, "network.player-trade-manager.frame-end-schema",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.PlayerTradeWireHeaderField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Multiplayer/Gameplay/PlayerTradeManager.cs",
                siteToken: "private void RequireTradeFrameEnd(",
                fallbackToken: "!IsCurrentTradeSession(binding) || !PlayerTradeWireCodec.EnsureWireFieldCoverage() ||",
                description: "After phase-body decoding, the captured session and header schema must still match before its handler proceeds; this is not settlement or item-mutation proof.");

            Add(entries, "network.player-trade-manager.send-schema",
                StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.PlayerTradeWireHeaderField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Multiplayer/Gameplay/PlayerTradeManager.cs",
                siteToken: "private bool SendTradeFrame(",
                fallbackToken: "!PlayerTradeWireCodec.EnsureWireFieldCoverage()",
                description: "The captured session and header schema are checked before callbacks and after the body writer before loopback or generic SendBinary handoff; later transport and settlement effects are outside this boundary.");

            Add(entries, "network.player-trade-readiness.codec-request-read-schema",
                StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.PlayerTradeReadinessField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Gameplay/PlayerTradeReadinessCodec.cs",
                siteToken: "public static bool TryDecodeRequest(",
                fallbackToken: "if (!EnsureRequestFieldCoverage() || payload == null",
                description: "The scalar 22-byte readiness request parser fails closed on its exact five-slot layout; it claims no reflected request DTO or settlement authority.");

            Add(entries, "network.player-trade-readiness.codec-request-write-schema",
                StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.PlayerTradeReadinessField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Gameplay/PlayerTradeReadinessCodec.cs",
                siteToken: "public static bool TryEncodeRequest(",
                fallbackToken: "if (!EnsureRequestFieldCoverage() ||",
                description: "The fixed 22-byte request writer validates the scalar field contract before encoding the session consent tuple.");

            Add(entries, "network.player-trade-readiness.codec-state-read-schema",
                StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.PlayerTradeReadinessField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Gameplay/PlayerTradeReadinessCodec.cs",
                siteToken: "public static bool TryDecodeState(",
                fallbackToken: "if (!EnsureStateRecordCoverage() || payload == null",
                description: "The 31-byte acknowledgement reader checks the exact seven-property immutable record before consuming bytes or creating state.");

            Add(entries, "network.player-trade-readiness.codec-state-write-schema",
                StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.PlayerTradeReadinessField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Gameplay/PlayerTradeReadinessCodec.cs",
                siteToken: "public static bool TryEncodeState(",
                fallbackToken: "if (!EnsureStateRecordCoverage() || state == null)",
                description: "The retained acknowledgement writer refuses a changed CLR record shape before serializing the seven fixed state fields.");

            Add(entries, "network.player-trade-readiness.gate-observe-schema",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.PlayerTradeReadinessField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Multiplayer/Gameplay/PlayerTradeReadinessGate.cs",
                siteToken: "public bool TryObserveState(PlayerTradeReadyState state)",
                fallbackToken: "if (!PlayerTradeReadinessCodec.EnsureWireFieldCoverage() ||",
                description: "A peer readiness state is retained or applied only after both request and acknowledgement contracts are current; stale buffered replies can still retire independently.");

            Add(entries, "network.player-trade-readiness.gate-request-schema",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.PlayerTradeReadinessField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Multiplayer/Gameplay/PlayerTradeReadinessGate.cs",
                siteToken: "public bool TryRequest(",
                fallbackToken: "if (!PlayerTradeReadinessCodec.EnsureWireFieldCoverage() ||",
                description: "Local readiness refusal precedes sequence reservation and edit-lock changes, preserving the existing request for recovery.");

            Add(entries, "network.player-trade-readiness.host-export-schema",
                StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.PlayerTradeReadinessField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Multiplayer/Gameplay/PlayerTradeReadinessHost.cs",
                siteToken: "public PlayerTradeReadyState GetState(bool inviter)",
                fallbackToken: "if (!PlayerTradeReadinessCodec.EnsureWireFieldCoverage())\n                return null;",
                description: "The host defers state export while either readiness contract is unavailable and preserves the existing healthy-schema inconsistency exception.");

            Add(entries, "network.player-trade-readiness.host-consent-schema",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.PlayerTradeReadinessField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Multiplayer/Gameplay/PlayerTradeReadinessHost.cs",
                siteToken: "public bool TrySetReady(",
                fallbackToken: "if (!PlayerTradeReadinessCodec.EnsureWireFieldCoverage())",
                description: "The pure host consent state machine does not advance request sequence or consent state under schema refusal; offer changes can still revoke stale consent.");

            Add(entries, "network.player-trade-readiness.manager-host-callback-schema",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.PlayerTradeReadinessField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Multiplayer/Gameplay/PlayerTradeManager.cs",
                siteToken: "private bool IsHostReadinessCommitCurrent(",
                fallbackToken: "!object.ReferenceEquals(expectedTrade.Readiness, expectedReadiness)",
                description: "Callback-capable proximity and terminal-history proof cannot retag consent to a replacement readiness object or offer tuple; commit effects remain outside this record contract.");

            Add(entries, "network.player-trade-readiness.manager-local-request-schema",
                StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.PlayerTradeReadinessField, StateOwnershipSurface.PlayerTradeWireHeaderField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Multiplayer/Gameplay/PlayerTradeManager.cs",
                siteToken: "public void PatchFinishOffer()",
                fallbackToken: "!PlayerTradeWireCodec.EnsureWireFieldCoverage() ||\n                !requestedCancellation.CanEdit",
                description: "The retained local offer sends no request and freezes no sequence if either frame schema, captured session context or post-GUI cancellation state has changed.");

            Add(entries, "network.player-trade-readiness.manager-receive-schema",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.PlayerTradeReadinessField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Multiplayer/Gameplay/PlayerTradeManager.cs",
                siteToken: "private void ReceiveReadinessState(",
                fallbackToken: "!IsLocalReadinessContextCurrent(",
                description: "After actor resolution, the captured local session, binding, readiness gate, cancellation gate and character target are rechecked before the state can mutate readiness UI or consent.");

            Add(entries, "network.player-trade-readiness.manager-ready-admission-schema",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.PlayerTradeReadinessField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Multiplayer/Gameplay/PlayerTradeManager.cs",
                siteToken: "private void HostHandleReady(",
                fallbackToken: "trade.SessionId != sessionId || !trade.Begun || trade.Committed ||\n                (sender != trade.Inviter && sender != trade.Invitee) ||",
                description: "Immediately before accepting a sender's readiness, the manager passively rechecks its own instance, begun uncommitted host trade, participant identity, session binding and both field contracts after callback-capable admission.");

            Add(entries, "ownership.trade-readiness.field-vocabulary",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.PlayerTradeReadinessField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Ownership/StateFieldManifest.TradeReadinessWireVocabulary.cs",
                siteToken: "internal static StateFieldDiagnostic[] ValidateManifest(",
                fallbackToken: "readiness owner, lane, disposition, field anchor, serialization condition or role sites changed",
                description: "Independent role metadata pins the scalar request separately from the exact immutable state record and permits only the designated readiness consent fields in the admitted lane.");

            Add(
                entries,
                "authority.player-params.host-checkpoint-permit",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.PlayerGameResParameter },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport,
                recurses: false,
                file: "Patches/Online/Players/PlayerParamSyncPatches.cs",
                siteToken: "internal static void SetHostCampaignCheckpointParameter(",
                fallbackToken: "!admission.TryEnterParameterSet(",
                description:
                    "Host-simulation values use one one-use permit bound to " +
                    "the captured host/session, local GameRes target, exact " +
                    "key, float bits and non-additive Set. Reentry, another " +
                    "key/value/Add/Clear, target replacement and session " +
                    "retirement are refused; the ordinary receive path " +
                    "supplies the admission before payload preparation.");

            Add(
                entries,
                "authority.player-death.local-transition",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.PlayerRootField,
                        StateOwnershipSurface.PlayerGameResParameter },
                new[] { StateOwnershipKind.Character },
                StateBoundaryFallback.RejectAndReport,
                recurses: false,
                file: "Multiplayer/Gameplay/PlayerDeathTransition.Native.cs",
                siteToken: "internal void Start()",
                fallbackToken: "if (!Finite(destination.x) || !Finite(destination.y) || !Finite(destination.z)) throw new Expired();",
                description:
                    "The local death/respawn transition mutates only the " +
                    "captured local player root and character parameters, " +
                    "under RequireCurrent identity/floor/control scope. It is " +
                    "not shared death authority or a campaign death receipt.");

            AddMutationPrimitive(
                entries,
                "player-params.add-to-params.gameres",
                "AddToParams_GameRes_Postfix(",
                "bool succeeded = wasTop && !state.Failed &&\n                    state.PostfixSeen && state.OriginalRan &&\n                    IsWrapperMutationCurrent(state);\n                if (!succeeded)\n                    return;\n\n                if (state.Parent != null)\n                {\n                    if (!SameWrapperRoots(state, state.Parent) ||\n                        !IsWrapperMutationCurrent(state.Parent))",
                "WorldGameObject.AddToParams(GameRes) is a generic " +
                "player-mutation primitive.");

            AddMutationPrimitive(
                entries,
                "player-params.add-to-params.string-float",
                "AddToParams_StringFloat_Postfix(",
                "bool succeeded = wasTop && !state.Failed &&\n                    state.PostfixSeen && state.OriginalRan &&\n                    IsWrapperMutationCurrent(state);\n                if (!succeeded)\n                    return;\n\n                if (state.Parent != null)\n                {\n                    if (!SameWrapperRoots(state, state.Parent) ||\n                        !IsWrapperMutationCurrent(state.Parent))",
                "WorldGameObject.AddToParams(string, float) is a generic " +
                "player-mutation primitive.");

            AddMutationPrimitive(
                entries,
                "player-params.sub-param",
                "SubParam_Postfix(",
                "bool succeeded = wasTop && !state.Failed &&\n                    state.PostfixSeen && state.OriginalRan &&\n                    IsWrapperMutationCurrent(state);\n                if (!succeeded)\n                    return;\n\n                if (state.Parent != null)\n                {\n                    if (!SameWrapperRoots(state, state.Parent) ||\n                        !IsWrapperMutationCurrent(state.Parent))",
                "WorldGameObject.SubParam(string, float) is a generic " +
                "player-mutation primitive.");

            AddMutationPrimitive(
                entries,
                "player-params.set-param.string-float",
                "SetParam_StringFloat_Postfix(",
                "bool succeeded = wasTop && !state.Failed &&\n                    state.PostfixSeen && state.OriginalRan &&\n                    IsWrapperMutationCurrent(state);\n                if (!succeeded)\n                    return;\n\n                if (state.Parent != null)\n                {\n                    if (!SameWrapperRoots(state, state.Parent) ||\n                        !IsWrapperMutationCurrent(state.Parent))",
                "WorldGameObject.SetParam(string, float) is a generic " +
                "player-mutation primitive.");

            AddMutationPrimitive(
                entries,
                "player-params.set-param.gameres",
                "SetParam_GameRes_Postfix(",
                "bool succeeded = wasTop && !state.Failed &&\n                    state.PostfixSeen && state.OriginalRan &&\n                    IsWrapperMutationCurrent(state);\n                if (!succeeded)\n                    return;\n\n                if (state.Parent != null)\n                {\n                    if (!SameWrapperRoots(state, state.Parent) ||\n                        !IsWrapperMutationCurrent(state.Parent))",
                "WorldGameObject.SetParam(GameRes) is a generic " +
                "player-mutation primitive.");

            AddMutationPrimitive(
                entries,
                "gameres.add",
                "GameRes_Add_Postfix(",
                "MarkDirty(stype)",
                "GameRes.Add(string, float) is the additive player-resource " +
                "primitive; every additive player resource reaches it.");

            AddMutationPrimitive(
                entries,
                "gameres.set",
                "GameRes_Set_Postfix(",
                "MarkDirty(type)",
                "GameRes.Set(string, float) is the replacing player-resource " +
                "primitive.");

            AddMutationPrimitive(
                entries,
                "gameres.clear",
                "GameRes_Clear_Postfix(",
                "CaptureClear(__instance, () =>\n                        IsSuccessfulPrimitiveMutation(__instance, true, __state))",
                "GameRes.Clear() is the whole-bag player-resource primitive; " +
                "it may remove campaign keys and is replayed as one snapshot.");

            AddMutationPrimitive(
                entries,
                "player.receive-smart-res",
                "ReceiveSmartRes_Prefix(",
                "TryAuthorizeSmartResWrite(",
                "WorldGameObject.ReceiveSmartRes bypasses the wrapper " +
                "primitives for dialogue answer rewards. In co-op the prefix " +
                "skips a GameRes write aimed at a remote player projection, and " +
                "a GameRes write on the local player unless its live authority " +
                "is current. Non-GameRes kinds and other targets stay native.");

            AddMutationPrimitive(
                entries,
                "player.remove-smart-res",
                "RemoveSmartRes_Prefix(",
                "TryAuthorizeSmartResPrice(",
                "WorldGameObject.RemoveSmartRes pays dialogue answer prices. " +
                "In co-op the prefix skips a relationship price (_rel or " +
                "_rel_<npc>) on the local player and logs it once per key. " +
                "Items, the derived quality keys, single-player and other " +
                "targets stay native, except under the spend fence: while " +
                "this machine applies another player's dialogue choice or an " +
                "observer replay is running, every price (a GameRes or an " +
                "item) on the local player is skipped.");

            AddMutationPrimitive(
                entries,
                "gamelogics.force-execute",
                "ForceExecute_Postfix()",
                "PublishChangedCampaignSnapshot()",
                "GameLogics.ForceExecute runs scripted world logic that can " +
                "mutate campaign parameters without a wrapper primitive.");

            AddMutationPrimitive(
                entries,
                "gamelogics.force-execute-cond",
                "ForceExecuteCond_Postfix()",
                "PublishChangedCampaignSnapshot()",
                "GameLogics.ForceExecuteCond runs conditional scripted world " +
                "logic that can mutate campaign parameters.");

            // These entries distinguish pure policy/composition helpers from
            // the two live mutation paths below. Enumerating a helper makes its
            // declared role visible; it does not make it an authority gate or
            // prove that a producer calls it.
            Add(entries, "authority.mixed-scalar.campaign-base-eligibility",
                StateBoundaryKind.GenericReadPrimitive,
                new[] { StateOwnershipSurface.PlayerGameResOverlayComposition,
                        StateOwnershipSurface.PlayerGameResParameter },
                new[] { StateOwnershipKind.Campaign,
                        StateOwnershipKind.Character,
                        StateOwnershipKind.ContextualSplit },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Ownership/StateOwnershipPolicy.cs",
                siteToken: "public static bool CanApplyMixedPlayerGameResCampaignBase(string key)",
                fallbackToken: "return TryGetPlayerGameResOverlayComposition(key, out composition) &&",
                description:
                    "Pure policy query: reports whether the declaration has a " +
                    "campaign base and reconciliation entry point. It has no " +
                    "product callers and is not a runtime authority gate.");

            Add(entries, "authority.mixed-scalar.campaign-base-inventory",
                StateBoundaryKind.GenericReadPrimitive,
                new[] { StateOwnershipSurface.PlayerGameResOverlayComposition },
                new[] { StateOwnershipKind.ContextualSplit,
                        StateOwnershipKind.Derived },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Ownership/StateOwnershipPolicy.cs",
                siteToken: "ValidatePlayerGameResOverlayCompositions()",
                fallbackToken: "mixed scalar has no declared campaign-base/overlay",
                description:
                    "Startup policy validator for the declared composition " +
                    "inventory; it checks declaration completeness in both " +
                    "directions but does not admit a live actor or mutation.");

            Add(entries, "authority.mixed-scalar.body-capacity-base",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.PlayerGameResOverlayComposition,
                        StateOwnershipSurface.PlayerGameResParameter },
                new[] { StateOwnershipKind.Campaign,
                        StateOwnershipKind.Character,
                        StateOwnershipKind.Derived },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Players/PersonalBuffState.cs",
                siteToken: "internal static bool TryEnsureCampaignBodyCapacityMinimum(",
                fallbackToken: "campaign body-capacity projection is unavailable",
                description:
                    "One mutation path applies the catalogued body_max " +
                    "campaign-capacity minimum over the validated local buff " +
                    "set while preserving that owner's buff overlay.");

            Add(entries, "authority.mixed-scalar.composition",
                StateBoundaryKind.GenericReadPrimitive,
                new[] { StateOwnershipSurface.PlayerGameResOverlayComposition },
                new[] { StateOwnershipKind.Campaign,
                        StateOwnershipKind.Character,
                        StateOwnershipKind.Derived },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Players/MixedCharacterStats.cs",
                siteToken: "internal static bool TryCompose(",
                fallbackToken: "if (!IsSupported(campaignAndOwner) || !IsSupported(composed))",
                description:
                    "Keyless arithmetic helper composes a campaign base, owner " +
                    "residual and local buff overlay in the declared float " +
                    "order. It has no actor/session binding and is not an " +
                    "authority or mutation gate.");

            Add(entries, "authority.mixed-scalar.perk-campaign-base",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.PlayerGameResOverlayComposition,
                        StateOwnershipSurface.PlayerGameResParameter },
                new[] { StateOwnershipKind.Campaign,
                        StateOwnershipKind.Character,
                        StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Progression/PerkBonusProjection.RuntimeUnlock.cs",
                siteToken: "internal static bool TryApplyRuntimePerkUnlock(",
                fallbackToken: "runtime perk unlock lacks exact live owner mixed-stat custody",
                description:
                    "One live mutation path applies the campaign perk-membership " +
                    "base for a single audited unlock after checking the exact " +
                    "owner mixed-stat custody and revalidating before writes.");

            // Delayed and transitive native work: the chunk worker only carries a
            // numeric interval snapshot, and the indoor-lighting renderer binding
            // belongs to one native update. Neither worker result nor preset flag
            // is permission to mutate a replaced world or renderer.
            Add(entries, "authority.chunk-interest.capture",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.PlayerMovementField },
                new[] { StateOwnershipKind.SessionRuntime,
                        StateOwnershipKind.Derived },
                StateBoundaryFallback.IgnoreAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.ChunkInterest.cs",
                siteToken: "internal OnlineChunkInterestCapture CaptureOnlineChunkInterest(int radiusX, int radiusY)",
                fallbackToken: "if (regions.Count == 0 || !OnlineChunkInterestSnapshot.TryCreate(regions.ToArray(), out var snapshot))",
                description:
                    "Main-thread capture derives a remote interest lease from " +
                    "authenticated current movement, the resumed character " +
                    "handle, the current remote component and its captured " +
                    "world root. This describes capture inputs, not worker-side " +
                    "native scheduling.");

            Add(entries, "authority.chunk-interest.visibility-apply",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.PlayerMovementField },
                new[] { StateOwnershipKind.SessionRuntime,
                        StateOwnershipKind.Derived },
                StateBoundaryFallback.IgnoreAndReport, recurses: false,
                file: "Patches/Online/World/OnlineChunkInterestPatches.cs",
                siteToken: "internal static void RevalidateVisibility(ChunkedGameObject chunk)",
                fallbackToken: "if (batch == null || !IsAlive(chunk) || chunk.destroyed ||\n                chunk.pending_to_remove || !chunk.can_go_inactive) return;",
                description:
                    "The main thread re-captures before visibility and pins the " +
                    "exact current MainGame, GameSave and world root. Both the " +
                    "remote-interest extension and the independent native-camera " +
                    "arm require the queued chunk to belong to that root. Unity " +
                    "fake-null game/root/chunk/transform values and hierarchy " +
                    "callbacks are checked, then the exact world is rechecked " +
                    "after remote interest before the final visibility write.");

            Add(entries, "authority.lighting.preset-scope",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.WeatherSnapshotField },
                new[] { StateOwnershipKind.SessionRuntime,
                        StateOwnershipKind.Derived },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Patches/Online/World/OnlineLightingPatches.cs",
                siteToken: "private static bool TryCaptureLightingOverrideScope(",
                fallbackToken: "engine.data.state != EnvironmentEngine.State.Inside",
                description:
                    "Capture refuses unless the current engine state is Inside " +
                    "and pins the accepted application session, main game, save, " +
                    "world root, engine, effect and preset. Apply revalidates all " +
                    "of them before the first preset flag write and again before " +
                    "the effect write; a replaced engine, preset or revoked " +
                    "session refuses before any write, and a replaced or missing " +
                    "effect only skips the effect write. Uninitialized Steam and " +
                    "a destroyed Unity world root refuse before writes. The prefix " +
                    "retains its scope before writing, and the finalizer idempotently " +
                    "restores flags only when this call changed them, not as new " +
                    "authorization.");

            Add(entries, "authority.bishop-departure.recheck",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.CampaignSaveField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Patches/Online/World/BishopScheduleRepairPatches.cs",
                siteToken: "private static IEnumerator RepairDeparture(",
                fallbackToken: "private static bool TryRevalidateDeparture(",
                description:
                    "The host's Bishop departure repair is a coroutine that yields " +
                    "between native events. It pins its session counter, save and " +
                    "host-issued world generation when it is queued. On the " +
                    "departure route one gate stands between each yield and the " +
                    "writes that follow it (stock confirmation, stop-walk retries, " +
                    "the on_back_to_start fallback and the semantic stock " +
                    "placement): after the going_home settle, on every pass of the " +
                    "route loop, before the fallback and after its settle. The gate " +
                    "stops the attempt when the session or the world generation " +
                    "changed or no Bishop resolves. It re-resolves the Bishop: the " +
                    "held reference while that is still the live Bishop with the " +
                    "pinned unique id, else the object with that id, else the one " +
                    "Bishop that carries the pending marker; a Bishop adopted by " +
                    "marker is not compared by unique id, and a destroyed or removed " +
                    "object never resolves. When only the world may not be mutated " +
                    "(pause, inventory, build mode, dialogue, sleep, a save freeze) " +
                    "the gate holds: nothing is written and the attempt asks again " +
                    "every frame, for at most ReadinessTimeoutSeconds. A hold that " +
                    "runs out ends the attempt but keeps the Bishop registered, so " +
                    "the next attempt resumes that departure. The readiness loop " +
                    "before the departure is not behind this gate; it uses its own " +
                    "session check and a fresh resolution on every pass. A stop " +
                    "writes nothing and the finally block queues a later attempt. " +
                    "It does not claim that the native going_home or " +
                    "on_back_to_start routes are atomic.");

            foreach (var site in new[]
            {
                new { Id = "network.trade-body.pre-native-decode", Kind = StateBoundaryKind.NetworkIngress, Site = "private void DispatchTradeMessage(", Guard = "!PlayerTradeBodyCodec.TryValidate((byte)phase, header.FromHost, body, 0, body.Length)" },
                new { Id = "network.trade-body.send", Kind = StateBoundaryKind.NetworkEgress, Site = "private bool SendTradeFrame(", Guard = "!PlayerTradeBodyCodec.TryValidate((byte)phase, fromHost, frame, bodyOffset, frame.Length - bodyOffset)" },
                new { Id = "authority.trade-body.post-decode", Kind = StateBoundaryKind.AuthorityAdmission, Site = "private void RequireTradeFrameEnd(", Guard = "!PlayerTradeBodyCodec.EnsureFieldCoverage((byte)phase)" }
            })
                Add(entries, site.Id, site.Kind, new[] { StateOwnershipSurface.PlayerTradeBodyField },
                    new[] { StateOwnershipKind.SessionRuntime }, StateBoundaryFallback.RejectAndReport, recurses: false,
                    file: "Multiplayer/Gameplay/PlayerTradeManager.cs", siteToken: site.Site, fallbackToken: site.Guard,
                    description: "Admit exact bounded trade body grammar before native decoding/send and recheck after callback-capable decoding; item authority remains a separate requirement.");
            Add(entries, "authority.weather.controller-bindings", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.WeatherSnapshotField }, new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Multiplayer/Environment/WeatherSnapshotState.cs", siteToken: "public bool IsNativeLifetimeCurrent()",
                fallbackToken: "!controllerBindings.IsCurrent(env)",
                description: "Retain exact local parameter-list, entry and configuration/binding identity without freezing weather scalar evolution or claiming transitive native effect authority.");

            var inventorySnapshotOwners = new[]
            {
                StateOwnershipKind.SessionRuntime,
                StateOwnershipKind.Campaign,
                StateOwnershipKind.Character,
                StateOwnershipKind.ContextualSplit,
                StateOwnershipKind.Derived
            };
            Add(
                entries,
                "authority.inventory.autopsy-body-cleanup",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.ItemField,
                        StateOwnershipSurface.InventorySnapshotField },
                new[] { StateOwnershipKind.Campaign,
                        StateOwnershipKind.ContextualSplit },
                StateBoundaryFallback.RejectAndReport,
                recurses: true,
                file: "Patches/Online/Gameplay/InventoryMutationSyncPatches.cs",
                siteToken: "private static void WorldGameObject_GiveItemToPlayersHands_Postfix(",
                fallbackToken: "if (InventorySync.IsSuppressingMutationCapture ||",
                description:
                    "The body-handoff postfix directly removes every body row " +
                    "from the autopsy inventory and then publishes. The only " +
                    "existing admission is remote-apply/chest-move suppression " +
                    "plus the table flag; it does not establish host/actor " +
                    "authority or revalidate the container after each removal.");

            Add(
                entries,
                "authority.profile.overhead-item-restore",
                StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.ItemField },
                new[] { StateOwnershipKind.Character },
                StateBoundaryFallback.RejectAndReport,
                recurses: false,
                file: "Patches/Saves/OverheadItemSavePatches.cs",
                siteToken: "public static void RestoreOverheadItem_Postfix()",
                fallbackToken: "private static bool IsRestoreCurrent(RestoreState state)",
                description:
                    "The post-game-start restore checks the native-startup receipt, " +
                    "then pins the game, save, player, inventory, character and " +
                    "marked item and, online, the local actor admission and lobby " +
                    "actor binding. It rechecks them before and after the native " +
                    "drop and before and after the native carry, and moves the item " +
                    "carry-first: the inventory row and its marker are removed only " +
                    "after the native setter has put exactly that item on the " +
                    "character. A refusal or a throw before the carry keeps the row " +
                    "for the next load. A stop after the carry leaves the item " +
                    "carried and still its marked row; the next admitted save " +
                    "removes that row before it serializes, and a drop before that " +
                    "save leaves a rare duplicate, never a loss. It does not claim " +
                    "native callback atomicity.");

            Add(entries, "network.inventory-snapshot-v2.capture-send", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.InventorySnapshotField }, inventorySnapshotOwners,
                StateBoundaryFallback.IgnoreAndReport, recurses: true,
                file: "Multiplayer/Gameplay/InventorySync.SnapshotSend.cs",
                siteToken: "private bool SendLocalSnapshotCore(",
                fallbackToken: "if (!snapshot.HasChanges)",
                description: "Capture the sender-owned mixed WGO candidate and host-only canonical drops, then queue only changed, encodable v2 state through the captured session's guarded reliable transport; queue admission is not delivery.");
            Add(entries, "network.inventory-snapshot-v2.capture-proof", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.InventorySnapshotField }, inventorySnapshotOwners,
                StateBoundaryFallback.RejectAndReport, recurses: true,
                file: "Multiplayer/Gameplay/InventorySync.SnapshotCapture.cs",
                siteToken: "private InventorySnapshot CaptureSnapshot(",
                fallbackToken: "!IsSnapshotCaptureProofPassiveCurrent(captureProof)",
                description: "Pin exact captured WGO registry references and campaign data/list identities plus the host drop list/rows through capture completion, guarded queue admission, and bookkeeping.");
            Add(entries, "network.inventory-snapshot-v2.codec-write", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.InventorySnapshotField }, inventorySnapshotOwners,
                StateBoundaryFallback.RejectAndReport, recurses: true,
                file: "Multiplayer/Gameplay/InventorySnapshotV2Codec.cs",
                siteToken: "internal static bool TryEncode(Snapshot snapshot, out byte[] payload)",
                fallbackToken: "if (!EnsureFieldCoverage() || !CanEncode(snapshot))",
                description: "The native-free v2 writer refuses changed record shapes or malformed bounded nested values before producing bytes.");
            Add(entries, "network.inventory-snapshot-v2.codec-read", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.InventorySnapshotField }, inventorySnapshotOwners,
                StateBoundaryFallback.RejectAndReport, recurses: true,
                file: "Multiplayer/Gameplay/InventorySnapshotV2Codec.cs",
                siteToken: "internal static bool TryDecode(byte[] payload, out Snapshot snapshot)",
                fallbackToken: "if (!EnsureFieldCoverage() || payload == null || payload.Length == 0 ||",
                description: "The native-free v2 reader rejects schema drift and malformed or trailing frame data before publishing a decoded candidate.");
            Add(entries, "authority.inventory-snapshot-v2.sender-session-admission", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.InventorySnapshotField }, inventorySnapshotOwners,
                StateBoundaryFallback.RejectAndReport, recurses: true,
                file: "Multiplayer/Gameplay/InventorySync.SnapshotReceive.cs",
                siteToken: "private bool TryCaptureSnapshotReceiveLease(",
                fallbackToken: "InventorySnapshotV2Admission.TryAdmitSender(",
                description: "Bind the authenticated sender, current lobby/session role, local character and current world targets before the v2 body enters application processing.");
            Add(entries, "network.inventory-snapshot-v2.decoded-direction-admission", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.InventorySnapshotField }, inventorySnapshotOwners,
                StateBoundaryFallback.RejectAndReport, recurses: true,
                file: "Multiplayer/Gameplay/InventorySync.SnapshotReceive.cs",
                siteToken: "private InventoryBaselineApplyResult ReceiveInventorySnapshot(",
                fallbackToken: "!InventorySnapshotV2Admission.TryAdmitDecoded(",
                description: "After pure frame decode, bind the embedded origin and host/client direction to the authenticated sender and captured current session.");
            Add(entries, "authority.inventory-snapshot-v2.pure-item-validation", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.InventorySnapshotField }, inventorySnapshotOwners,
                StateBoundaryFallback.RejectAndReport, recurses: true,
                file: "Multiplayer/Gameplay/InventorySync.SnapshotReceive.cs",
                siteToken: "TryValidateSnapshotItemTrees(snapshot)",
                fallbackToken: "if (!TryValidateSnapshotItemTrees(snapshot))",
                description: "Recursively validate every serialized Item tree against the campaign child policy before any native Item deserializer runs.");
            Add(entries, "authority.inventory-snapshot-v2.native-item-preparation", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.InventorySnapshotField }, inventorySnapshotOwners,
                StateBoundaryFallback.RejectAndReport, recurses: true,
                file: "Multiplayer/Gameplay/InventorySync.SnapshotReceive.cs",
                siteToken: "private bool TryPrepareSnapshotItems(",
                fallbackToken: "if (snapshot == null || isCurrent == null || !isCurrent())",
                description: "Materialize already-validated items only while the captured sender/session/world and exact authorized WGO target remain current across native callbacks.");
            Add(entries, "network.inventory-snapshot-v2.authorized-install", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.InventorySnapshotField }, inventorySnapshotOwners,
                StateBoundaryFallback.RejectAndReport, recurses: true,
                file: "Multiplayer/Gameplay/InventorySync.SnapshotApply.cs",
                siteToken: "private bool ApplySnapshotCore(",
                fallbackToken: "if (snapshot == null || prepared == null ||",
                description: "Install only prepared campaign WGO/drop contents into exact current targets; personal character state and stale targets are not overwritten by a peer proposal.");
            Add(entries, "network.inventory-snapshot-v2.baseline-publication", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.InventorySnapshotField }, inventorySnapshotOwners,
                StateBoundaryFallback.RetainCurrentAndReport, recurses: true,
                file: "Multiplayer/Gameplay/InventorySync.SnapshotReceive.cs",
                siteToken: "private InventoryBaselineApplyResult ReceiveInventorySnapshot(",
                fallbackToken: "InventorySnapshotV2ReceiveFlow.TryPublish(",
                description: "Publish applied cursor and fingerprint baselines only after authorized installation, relay/flush work and current-lease checks have completed.");
            Add(entries, "network.inventory-baseline.host-capture", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.InventorySnapshotField, StateOwnershipSurface.StateBaselineEnvelope },
                inventorySnapshotOwners,
                StateBoundaryFallback.RejectAndReport, recurses: true,
                file: "Multiplayer/Gameplay/InventorySync.Baselines.cs",
                siteToken: "internal bool TryCaptureReceiverBaseline(Func<bool> isStillReady, out byte[] payload)",
                fallbackToken: "TryCommitOutgoingSnapshotSequence(",
                description: "Freeze a full host-only WGO/drop inventory offer and reserve the shared uint sequence only after capture, actor, native-root, session and receiver-readiness proofs remain current.");
            Add(entries, "authority.inventory-baseline.full-install", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.InventorySnapshotField, StateOwnershipSurface.StateBaselineEnvelope },
                inventorySnapshotOwners,
                StateBoundaryFallback.RetainCurrentAndReport, recurses: true,
                file: "Multiplayer/Gameplay/InventorySync.SnapshotReceive.cs",
                siteToken: "private InventoryBaselineApplyResult ReceiveInventorySnapshot(",
                fallbackToken: "InventorySnapshotV2Codec.TryDecodeFullHostBaseline(",
                description: "Admit only the targeted admitted-host full snapshot, preserve pending local changes, prove exact receiver census and native readback, and publish Applied only after the complete replacement succeeds.");

            var inventoryOperationOwners = new[]
            {
                StateOwnershipKind.SessionRuntime,
                StateOwnershipKind.Campaign,
                StateOwnershipKind.Character,
                StateOwnershipKind.ContextualSplit
            };
            Add(entries, "network.inventory-operation-v3.outbound-capture-preflight", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.InventoryOperationV3Field }, inventoryOperationOwners,
                StateBoundaryFallback.RejectAndReport, recurses: true,
                file: "Multiplayer/Gameplay/InventorySync.OperationV3LocalProducers.cs",
                siteToken: "internal bool TryBeginChestMove(",
                fallbackToken: "if (!InventoryOperationV3Codec.EnsureFieldCoverage())",
                description: "Require v3 schema coverage before starter/container preparation. After permitted preparation, pin and admission-check the selected Item tree before vanilla movement; clients also preflight bounded request framing, then encode the actual post-move delta and operation ID.");
            Add(entries, "authority.inventory-operation-v3.personal-use-schema-refusal", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.InventoryOperationV3Field }, inventoryOperationOwners,
                StateBoundaryFallback.RetainCurrentAndReport, recurses: true,
                file: "Multiplayer/Gameplay/InventorySync.OperationV3LocalProducers.cs",
                siteToken: "internal bool TryDeferPersonalConsumableUse(",
                fallbackToken: "return suppressVanilla;",
                description: "An eligible client personal-use operation remains deferred when schema coverage is unavailable, so a schema refusal cannot fall through to unvalidated vanilla consumption.");
            Add(entries, "network.inventory-operation-v3.codec-write", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.InventoryOperationV3Field }, inventoryOperationOwners,
                StateBoundaryFallback.RejectAndReport, recurses: true,
                file: "Multiplayer/Gameplay/InventoryOperationV3Codec.cs",
                siteToken: "internal static bool TryEncode(ChestMoveRequest request, out byte[] payload)",
                fallbackToken: "if (!EnsureFieldCoverage() || !CanEncode(request))",
                description: "Bounded native-free writers preserve all six legacy v3 layouts while refusing shape drift, invalid primitive fields, excess list counts and cumulative UTF-8 frame overflow before frame allocation.");
            Add(entries, "network.inventory-operation-v3.codec-read", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.InventoryOperationV3Field }, inventoryOperationOwners,
                StateBoundaryFallback.RejectAndReport, recurses: true,
                file: "Multiplayer/Gameplay/InventoryOperationV3Codec.cs",
                siteToken: "internal static bool TryDecode(byte[] payload, out byte subtype, out object record)",
                fallbackToken: "if (!EnsureFieldCoverage() || payload == null || payload.Length < 2 ||",
                description: "Pure v3 framing checks exact subtype layout, canonical booleans/lengths, strict UTF-8, bounded counts/positions and exact EOF before any Item materialization or processed-operation state.");
            Add(entries, "authority.inventory-operation-v3.initial-direction-admission", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.InventoryOperationV3Field }, inventoryOperationOwners,
                StateBoundaryFallback.RejectAndReport, recurses: true,
                file: "Multiplayer/Gameplay/InventorySync.OperationV3Lifetime.cs",
                siteToken: "private bool TryCaptureInboundOperationV3Lease(",
                fallbackToken: "transport.IsCurrentLobbyMember(sender)",
                description: "The initial dispatcher binds request directions to validated admitted remote members and result directions to the exact current lobby owner, with the existing personal-use capability gate; long-lived callback leases remain a later leaf.");
            Add(entries, "authority.inventory-operation-v3.pure-item-tree-preflight", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.InventoryOperationV3Field }, inventoryOperationOwners,
                StateBoundaryFallback.RejectAndReport, recurses: true,
                file: "Multiplayer/Gameplay/InventorySync.OperationV3.cs",
                siteToken: "private static bool TryValidateInventoryOperationV3Items(byte subtype, object record)",
                fallbackToken: "BoundedItemJson.TryValidate(",
                description: "After framing and direction admission, preflight every Item tree that the six existing handlers could materialize, preserving Campaign versus character-shadow contexts and skipping legacy personal WGO result rows.");
            Add(entries, "network.inventory-operation-v3.handler-dispatch", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.InventoryOperationV3Field }, inventoryOperationOwners,
                StateBoundaryFallback.RejectAndReport, recurses: true,
                file: "Multiplayer/Gameplay/InventorySync.OperationV3.cs",
                siteToken: "private void HandleChestPayload(CSteamID senderID, byte[] payload)",
                fallbackToken: "InventoryOperationV3ReceiveFlow.TryDispatch(",
                description: "The production dispatch adapter enters a typed legacy handler only after whole-frame decode, current sender/direction checks, Item-tree preflight and a final schema-coverage recheck.");
            Add(entries, "network.inventory-operation-v3.campaign-result-install", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.InventoryOperationV3Field }, inventoryOperationOwners,
                StateBoundaryFallback.RetainCurrentAndReport, recurses: true,
                file: "Multiplayer/Gameplay/InventorySync.OperationV3Handlers.cs",
                siteToken: "private void HandleChestMoveResult(",
                fallbackToken: "applied = ApplyChestWgoEntry(",
                description: "Only the host's optional campaign WGO entry is installed and baselined, behind the lease-bound typed-campaign fence (InventorySync.OperationV3ChestFence.cs) on a typed session; a withheld entry advances neither revision nor baseline, and addressed optimistic personal settlement remains separate from campaign state.");
            Add(entries, "authority.inventory-operation-v3.personal-checkpoint-shadow", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.InventoryOperationV3Field }, inventoryOperationOwners,
                StateBoundaryFallback.RetainCurrentAndReport, recurses: true,
                file: "Multiplayer/Gameplay/InventorySync.OperationV3PersonalHandlers.cs",
                siteToken: "private void HandlePersonalInventoryCheckpoint(",
                fallbackToken: "remotePersonalInventoryCheckpoints[actorSteamId]",
                description: "Admitted client checkpoint data remains a host validation shadow keyed by that actor and is never installed into the host's local personal inventory; callback atomicity and durable custody remain out of scope.");

            // WP-5 receive lanes (2026-11-14). Each row names the handler that holds the lane's real check
            // in its own file. A transport forwarder that only decodes and raises an event has no check of its
            // own, so it is not named (see OPCODE_OWNERSHIP_BOUNDARY.md).
            var hostSaveTransferOwners = new[]
            {
                StateOwnershipKind.SessionRuntime,
                StateOwnershipKind.Campaign,
                StateOwnershipKind.Character
            };
            Add(entries, "network.host-save-list.receive", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.HostSaveTransferField }, hostSaveTransferOwners,
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Session/HostSaveListSync.cs",
                siteToken: "private static void OnHostSaveListReceived(",
                fallbackToken: "if (!IsCurrentHostReply(senderID)) return;",
                description: "A host save list replaces the displayed slots only from the exact current host reply of the bound client scope. The transport forwarder decodes the frame and raises the event, with no sender check of its own.");
            Add(entries, "network.host-save-selected.receive", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.HostSaveTransferField }, hostSaveTransferOwners,
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Session/HostSaveListSync.cs",
                siteToken: "private static void OnHostSaveSelectedReceived(",
                fallbackToken: "if (!IsCurrentHostReply(senderID)) return;",
                description: "A host save selection changes the displayed selection only from the exact current host reply. The transport forwarder decodes the frame and raises the event, with no sender check of its own.");
            Add(entries, "network.host-save-list-request.receive", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.HostSaveTransferField }, hostSaveTransferOwners,
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Session/HostSaveListSync.cs",
                siteToken: "private static void OnHostSaveListRequestedByClient(",
                fallbackToken: "scope.Binding.Role != ActorOperationSessionRole.Host",
                description: "Only the host builds and sends a save list, and only to an admitted, compatible lobby member; any other request is logged and ignored. The reply is a send, and the handler changes no state.");
            Add(entries, "network.multiplayer-save.receive", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.HostSaveTransferField }, hostSaveTransferOwners,
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.MultiplayerSave.cs",
                siteToken: "private void HandleMultiplayerSaveMessage(",
                fallbackToken: "MultiplayerSaveReceiveGate.IsLaneAdmittedSender(",
                description: "With the multi-member setting off, a frame cancels an open cut only when the lane's sender judgment admits its sender (finding F1). The disabled answer is a message only. With the setting on, the host checkpoint production's receive step judges the sender, outside this file.");
            Add(entries, "network.host-command.request.receive", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.HostCommandFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.HostCommand.cs",
                siteToken: "private void HandleHostCommandRequestFrame(",
                fallbackToken: "hostCommandIngressRefusal.Refuse(Op.HostCommandRequest,",
                description: "The host admits the sender before any byte is decoded, decodes the message bounds, and hands the frame to the dispatcher with the transport sender; a peer with no composition, a client, refuses it. A refused or dropped request changes no state and gets no answer. An admitted member gets exactly one result.");
            Add(entries, "network.host-command.result.receive", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.HostCommandFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.HostCommand.cs",
                siteToken: "private void HandleHostCommandResultFrame(",
                fallbackToken: "hostCommandIngressRefusal.Refuse(Op.HostCommandResult,",
                description: "A received result frame (opcode 131) is offered first to the client sender. A client applies a result only when it comes from its bound host, names its own actor and epoch, and answers a request the sender tracks; the tracker then applies it once, and the sender adopts the heads it states only if they do not go down. Any other frame goes to the heads store (see network.host-command.heads-notice.receive) and, failing that, is refused, which is logged once per peer. Only the host sends 131.");
            Add(entries, "network.host-command.request.send", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.HostCommandFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.HostCommand.cs",
                siteToken: "private void SendHostCommandRequest(",
                fallbackToken: "SendBinary(new CSteamID(hostSteamId), message, EP2PSend.k_EP2PSendReliable);",
                description: "A client sends one request, opcode 130, to its bound host over the reliable path. The client sender builds each message from a request it tracks, and a retry carries the same bytes. Nothing else is sent to the host by this path, and no other peer is a recipient.");
            Add(entries, "network.host-command.result.send", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.HostCommandFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.HostCommand.cs",
                siteToken: "private void SendHostCommandResult(",
                fallbackToken: "SendBinary(new CSteamID(recipientSteamId), message, EP2PSend.k_EP2PSendReliable);",
                description: "The host sends one opcode 131 message to the admitted sender of one request or heads query, over the reliable path. For a request the message is the dispatcher's own result, wrapped by the codec. For a heads query it is that member's heads notice. The receiver calls this send at most once per message.");
            Add(entries, "network.host-command.heads-notice.receive", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.HostCommandFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.HostCommand.cs",
                siteToken: "private void HandleHostCommandResultFrame(",
                fallbackToken: "if (store != null && store.TryAccept(senderID.m_SteamID, data, length, out _))",
                description: "A client accepts a heads notice (opcode 131, heads notice kind) only from the host its session was begun for. The store then checks that the message is one canonical notice that lists its own actor, and that the epoch is not older than the stored one or the session's, and that no head goes down within an epoch. A refusal changes nothing; the frame is then refused as a result. The host's composition sends the notice once per admission.");
            Add(entries, "network.host-command.heads-notice.send", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.HostCommandFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.HostCommand.cs",
                siteToken: "internal void SendHostCommandHeadsNotice(",
                fallbackToken: "SendHostCommandResult(recipientSteamId, message);",
                description: "The host sends one heads notice, opcode 131, to one admitted member over the reliable path. The composition calls this once when the member is admitted, and encodes only a canonical record. The receiver's answer to that member's heads query is sent by the result send (network.host-command.result.send), not here. Nothing else is sent to the member by this path.");
            Add(entries, "network.host-command.heads-query.receive", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.HostCommandFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.HostCommand.cs",
                siteToken: "private void HandleHostCommandRequestFrame(",
                fallbackToken: "composition.Receiver.Receive(",
                description: "A heads query (decision Z, opcode 130, no operation ID) is taken by the receiver after the sender is admitted and the message bounds are read, and never reaches the dispatcher. The host answers only an admitted member's query for its own actor and the current epoch, with that member's heads notice, and only within a per-member window. Any other query gets no answer and changes nothing.");
            Add(entries, "network.host-command.heads-query.send", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.HostCommandFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.HostCommand.cs",
                siteToken: "private void TickHostCommandClient(",
                fallbackToken: "SendHostCommandRequest(sender.HostSteamId, headsQuery);",
                description: "A client whose heads store has begun but holds no heads sends one heads query to its bound host, then no sooner than three seconds after the last. It stops when heads arrive, the epoch changes, the lobby is left or the host leaves. The query carries the client's own actor and epoch only.");

            Add(entries, "network.save-binary-refusal.receive", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.HostSaveTransferField }, hostSaveTransferOwners,
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Session/SaveTransferManager.cs",
                siteToken: "public static void HandleBinaryMessage(",
                fallbackToken: "if (refusedBinarySaveFrameWarnings >= MaxRefusedBinarySaveFrameWarnings)",
                description: "The binary save opcodes 40 to 44 (SaveRequest, SaveStart, SaveChunk, SaveEnd and SaveAck), which stay reserved, are refused for every sender before the frame is read. The only effect is a bounded warning log, so no transfer is started, fed, finished or reset.");
            Add(entries, "network.checkpoint-transfer.receive", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.HostSaveTransferField }, hostSaveTransferOwners,
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.CheckpointTransferRuntime.cs",
                siteToken: "internal void HandleCheckpointTransferMessage(",
                fallbackToken: "frame.SessionEpoch != session.Epoch) return;",
                description: "A checkpoint frame is bound to the exact lobby, host and session epoch of the current world-entry session, and its inner kind must be one the sender may author, before either the host request path or the client frame path runs.");
            Add(entries, "network.joiner-profile-commit.receive", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.HostSaveTransferField }, hostSaveTransferOwners,
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Players/JoinerProfileManager.CaptureCommit.cs",
                siteToken: "public void HandleHostSaveCommit(",
                fallbackToken: "if (!scope.TryBindHost(senderID, requireSender: true))",
                description: "A host save commit is accepted only when the joiner's profile scope is bound to the sender as its host, and the commit is admitted as current before the profile is saved. The commit's save identity is parsed first and refused when malformed.");
            Add(entries, "network.native-bootstrap-enrollment.receive", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.HostSaveTransferField }, hostSaveTransferOwners,
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.NativeBootstrapEnrollment.cs",
                siteToken: "partial void HandleNativeBootstrapEnrollmentMessage(CSteamID sender,",
                fallbackToken: "NativeBootstrapEnrollmentReceiveGate.TryAdmit(sender.m_SteamID, data,",
                description: "A newcomer prepare is first offered to the newcomer entrant, which accepts only the exact host's prepare for the local entrant. Every other frame passes NativeBootstrapEnrollmentReceiveGate.TryAdmit (session tuple, role, sender, expectation) before decoding. The coordinator then checks the exact attempt, request and H1 state before each change.");

            var cutsceneOwners = new[]
            {
                StateOwnershipKind.SessionRuntime,
                StateOwnershipKind.Character
            };
            Add(entries, "network.cutscene-sync.receive", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.CutsceneSessionField }, cutsceneOwners,
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Patches/Online/Progression/CutsceneSyncPatches.cs",
                siteToken: "private static void OnCutsceneSyncReceived(",
                fallbackToken: "if (string.IsNullOrEmpty(scriptName) || senderID == CSteamID.Nil)",
                description: "A cutscene sync with a nil sender or an empty script is dropped before any presentation starts. The sender's host-required check and the actor binding run in RetainedCutsceneSessionCoordinator.Receive, outside this file, before its first runtime write.");
            Add(entries, "network.cutscene-complete.receive", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.CutsceneSessionField }, cutsceneOwners,
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Patches/Online/Progression/CutsceneSyncPatches.cs",
                siteToken: "private static void OnCutsceneCompleteReceived(",
                fallbackToken: "CompleteRemoteCutscenePresentation(",
                description: "Completion reaches the game only through CompleteRemoteCutscenePresentation, which needs the exact retained record whose sender matches (TryCaptureRemoteCutsceneCompletion). The script's catalogued personal item grants then reach the local observer, as the story repair design records (STORY_REPAIR_INVENTORY.md). Caveat C1: the sender can be any admitted peer whose session the observer retained.");
            Add(entries, "network.cutscene-camera.receive", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.CutsceneSessionField }, cutsceneOwners,
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Patches/Online/Progression/CutsceneSyncPatches.cs",
                siteToken: "private static void OnCutsceneCameraReceived(",
                fallbackToken: "if (session == null || session.SenderID != senderID)",
                description: "A camera command is applied only when the sender is a remote player and owns the live remote cutscene session. Otherwise it is ignored before any camera or actor write.");
            Add(entries, "network.cutscene-walk-to.receive", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.CutsceneSessionField }, cutsceneOwners,
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Session/OnlineCoopManager.ObservedMovement.cs",
                siteToken: "private void OnCutsceneWalkToReceived(",
                fallbackToken: "if (!CutsceneWalkSenderOwnsAuthority(senderID, diggerPos))",
                description: "A walk moves the local character, so it is refused unless the sender owns a selected, pending or retained cutscene session, its current observed record or an active observed NPC interaction, or its own deferred cutscene has completed at this origin in the current world generation (decision 37). The refusal comes before any lease, deferral or movement (finding F2).");

            var debugOwners = new[]
            {
                StateOwnershipKind.Character,
                StateOwnershipKind.SessionRuntime
            };
            Add(entries, "network.debug-give-request.receive", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.DebugCommandField }, debugOwners,
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Chat/DebugCommands/GiveCommand.cs",
                siteToken: "internal static void HandleGiveRequestMessage(",
                fallbackToken: "if (lobby == null || !lobby.IsInLobby || !lobby.IsHost ||",
                description: "The host admits a /give request only from an authenticated, admitted, compatible member while cheats are on, and the target must be a current member. A target that is the host gets the item locally; any other target gets a grant.");
            Add(entries, "network.debug-give-grant.receive", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.DebugCommandField }, debugOwners,
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Chat/DebugCommands/GiveCommand.cs",
                siteToken: "internal static void HandleGiveGrantMessage(",
                fallbackToken: "senderId != hostId || !p2p.IsCurrentLobbyMember(senderId) ||",
                description: "A /give grant changes the local character only when it comes from the exact current lobby host, from a compatible admitted member, and the grant is applied to that character.");
            Add(entries, "network.debug-give-result.receive", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.DebugCommandField }, debugOwners,
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Chat/DebugCommands/GiveCommand.cs",
                siteToken: "internal static void HandleGiveResultMessage(",
                fallbackToken: "!SteamP2PManager.Instance.IsCurrentLobbyMember(senderId))",
                description: "A /give result from the exact current lobby host is shown in chat only. It changes no character state.");
            Add(entries, "network.debug-kill-request.receive", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.DebugCommandField }, debugOwners,
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Chat/DebugCommands/KillCommand.cs",
                siteToken: "internal static void HandleKillRequestMessage(",
                fallbackToken: "!senderIsAdmittedMember ||",
                description: "The host admits a /kill request only from an authenticated, admitted, compatible member while cheats are on, then validates the target as a current member. A target that is the host is killed locally; any other target gets a grant.");
            Add(entries, "network.debug-kill-grant.receive", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.DebugCommandField }, debugOwners,
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Chat/DebugCommands/KillCommand.cs",
                siteToken: "internal static void HandleKillGrantMessage(",
                fallbackToken: "p2p == null || !p2p.IsCurrentLobbyMember(senderId) ||",
                description: "A /kill grant kills the local character only when it comes from the exact current lobby host, from a compatible admitted member, while cheats are enabled.");
            Add(entries, "network.debug-kill-result.receive", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.DebugCommandField }, debugOwners,
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Chat/DebugCommands/KillCommand.cs",
                siteToken: "internal static void HandleKillResultMessage(",
                fallbackToken: "!SteamP2PManager.Instance.IsCurrentLobbyMember(senderId))",
                description: "A /kill result from the exact current lobby host moves one of this peer's own intent records along the lane order, then is shown in chat. It changes no character state.");
            Add(entries, "network.debug-kill-outcome.receive", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.DebugCommandField }, debugOwners,
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Chat/DebugCommands/KillCommand.cs",
                siteToken: "internal static void HandleKillOutcomeMessage(",
                fallbackToken: "online.GetRemotePlayer(senderId) == null ||",
                description: "The host accepts a /kill outcome only from the admitted, compatible member that is the target of a known intent it approved, in the current epoch. It then records the stage once and tells the issuer. It changes no character state.");

            // P2B-S11: the lobby, start, kick, ping, probe and reply control lanes. Each row names the
            // receive site and the check that judges its sender, or the request it answers, as far as that
            // check stands in the site's own file. No lane here writes campaign or character state; each
            // moves only this peer's own connection, lobby or screen state, or answers its sender alone.
            // The pure transport forwarders that only decode and raise an event are not rows: each is an
            // alias entry of scripts/state-boundary-completeness-allowlist.json naming its subscriber.
            var sessionControlOwners = new[] { StateOwnershipKind.SessionRuntime };
            Add(entries, "network.session-control.invite.receive", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.SessionControlField }, sessionControlOwners,
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.cs",
                siteToken: "private void HandleInviteMessage(",
                fallbackToken: "!SteamLobbyManager.TryValidateHostCompatibility(",
                description: "An invite only shows a notification: the invite prompt when the sender's version, protocol, game build and authority settings are compatible, and a plain incompatibility notice when they are not. It changes no lobby, campaign or character state until the player accepts. A sender outside the lobby reaches this handler only through the pre-lobby judgment (an immediate friend, the host of a pending lookup or a player in its short admission window), and a member passes the application gate. The inviter name and lobby ID are the sender's own claims, so the player's accept is what joins. The named check is a content refusal, not a sender check: the handler judges no sender itself.");
            Add(entries, "network.session-control.lobby-request.receive", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.SessionControlField }, sessionControlOwners,
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.cs",
                siteToken: "private void HandleLobbyRequest(",
                fallbackToken: "!lobbyManager.IsHost)",
                description: "A lobby request writes nothing. Only the host of the lobby answers it: a client of the same lobby keeps the default Friends visibility (only the host's lobby creation sets it), so its own private-session check could never refuse, and it ignores the request instead, which keeps a private session's lobby ID from reaching a client's own Steam friends. A host in a private session ignores the request from everyone; any other host sends its own lobby ID and versions back to the requester alone, echoing only the request ID. A sender outside the lobby reaches this handler only through the pre-lobby judgment; a member passes the application gate.");
            Add(entries, "network.session-control.lobby-info.receive", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.SessionControlField }, sessionControlOwners,
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.cs",
                siteToken: "private void HandleLobbyInfo(",
                fallbackToken: "lobbyLookup.Match(senderID.m_SteamID,",
                description: "A host's lobby info starts a join only for the current pending lookup: the sender must be the expected host, the request ID the one sent, and the deadline not passed. An unsolicited, stale, late or uncorrelated reply joins nothing, and the DLC and version checks run before any join. A sender outside the lobby reaches this handler only while a lookup of it is pending.");
            Add(entries, "network.session-control.ping.receive", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.SessionControlField }, sessionControlOwners,
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.cs",
                siteToken: "private void HandlePing(",
                fallbackToken: "return PreLobbyAdmissionPolicy.Judge(data, length, lookupPending, senderAllowed);",
                description: "A ping writes nothing: the peer echoes the sender's own timestamp back to the sender alone, over the unreliable path. The handler has no sender check of its own. A sender outside the lobby is judged before it by the pre-lobby policy (an immediate friend, the host of a pending lookup or a player in its short admission window), and a member passes the application gate.");
            Add(entries, "network.session-control.lobby-kick.receive", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.SessionControlField }, sessionControlOwners,
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.cs",
                siteToken: "private void HandleLobbyKickMessage(",
                fallbackToken: "!IsExactCurrentLobbyOwner(senderID))",
                description: "A kick is raised only on a client, and only when the sender is the exact current lobby owner; any other sender is dropped with a warning before the reason is read. The reason is bounded and the frame has no trailing bytes. The subscribers change only this peer's own lobby and screen.");
            Add(entries, "network.session-control.lobby-kick.coop-manager", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.SessionControlField }, sessionControlOwners,
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Session/OnlineCoopManager.cs",
                siteToken: "private void OnLobbyKickReceived(",
                fallbackToken: "lobbyOwner != CSteamID.Nil && senderID != lobbyOwner",
                description: "In a started online game a client leaves the lobby and returns to the title only when the sender is the lobby owner, and a host ignores it. A Nil owner skips this comparison; the transport forwarder, which raises the event only for the exact current owner, covers that case.");
            Add(entries, "network.session-control.lobby-kick.lobby-screen", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.SessionControlField }, sessionControlOwners,
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "UI/Lobby/LobbyGUI.cs",
                siteToken: "private void OnLobbyKickReceived(",
                fallbackToken: "lobbyOwner != CSteamID.Nil && senderID != lobbyOwner",
                description: "On the lobby screen, while no online game is running, a client leaves the lobby and returns to the multiplayer menu only when the sender is the lobby owner. A Nil owner skips this comparison; the transport forwarder, which raises the event only for the exact current owner, covers that case.");
            Add(entries, "network.session-control.game-start.coop-manager", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.SessionControlField }, sessionControlOwners,
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Session/OnlineCoopManager.cs",
                siteToken: "private void OnGameStartReceivedFromHost(",
                fallbackToken: "hostID != lobbyOwner)",
                description: "A game start records the host and the save slot as pending only for the world-entry attempt the transport holds as current, only from the exact lobby owner while in the lobby, and only before a world is running. It writes no campaign or character state.");
            Add(entries, "network.session-control.game-start.lobby-screen", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.SessionControlField }, sessionControlOwners,
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "UI/Lobby/LobbyGUI.GameStart.cs",
                siteToken: "private void OnGameStartReceived(",
                fallbackToken: "hostID != lobbyOwner)",
                description: "A game start begins the client's load (the save wait, or the new-game entrant route) only from the exact lobby owner while in the lobby, only before a world is running, and only for the world-entry attempt the transport holds as current. It writes no campaign or character state itself.");
            Add(entries, "network.session-control.cosmetics-request.receive", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.SessionControlField }, sessionControlOwners,
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Cosmetics/CosmeticsSync.cs",
                siteToken: "private void OnCosmeticsRequested(",
                fallbackToken: "SendCosmeticsTo(senderID);",
                description: "A cosmetics request writes nothing: the peer sends its own cosmetics back to the requester alone. The handler has no sender check of its own; the reply's send admits its recipient (a current lobby member that is not this peer, with validated compatibility, in the bound session) and rechecks before it is queued, so a non-member's request gets no answer. The queued send is the catalogued network.cosmetics.queue site.");
            Add(entries, "network.session-control.peer-health-probe.receive", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.SessionControlField }, sessionControlOwners,
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.NativeRouteHealth.cs",
                siteToken: "private void HandlePeerHealthProbe(",
                fallbackToken: "!IsNativeProbeMember(senderID) ||",
                description: "A native-route probe or answer is taken only from a member whose compatibility is validated, while a live session is bound; the monitor then accepts it only for the exact lobby and session epoch, and for the sender's bound transport nonce when that is known, and drops anything else without a log line. An accepted probe is answered over the native route to its sender alone. It changes only that member's liveness record.");
            Add(entries, "network.session-control.ping-result.server-browser", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.SessionControlField }, sessionControlOwners,
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "UI/Lobby/ServerBrowserGUI.cs",
                siteToken: "private void OnPingResultReceived(",
                fallbackToken: "if (entry.HostSteamID == hostID)",
                description: "A ping result ends the probe of the replying host and changes only the server-browser row whose host is that peer, as a display value. The probe removal runs before the row match. The transport raises the event only for a pong from a peer this player has pinged, so it writes no session state.");
            Add(entries, "network.session-control.ping-result.indicator", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.SessionControlField }, sessionControlOwners,
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "UI/Players/PingIndicator.cs",
                siteToken: "private void OnPingResult(",
                fallbackToken: "if (!peerStates.TryGetValue(steamID.m_SteamID, out state))\n                return;\n\n            if (worldLoading || state.SentWhileLoading)",
                description: "A ping result is stored only for a peer the indicator already tracks, as a display value, and is ignored for any other peer. The transport raises it only for a pong from a peer this player has pinged.");
            Add(entries, "network.session-control.unstarted-roster-departure.lobby-screen", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.SessionControlField }, sessionControlOwners,
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "UI/Lobby/LobbyGUI.HostStart.cs",
                siteToken: "private static void OnUnstartedRosterDeparture(",
                fallbackToken: "!ReferenceEquals(pending.Authority.Attempt, attempt)",
                description: "A roster departure is a local notice from the transport with no sender. It schedules the host's rebuild of an unstarted start only when it names the exact attempt the pending start holds, and the rebuild checks that attempt again on the later frame. Any other attempt is ignored.");
            Add(entries, "network.session-control.running-join-resolved.lobby-screen", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.SessionControlField }, sessionControlOwners,
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "UI/Lobby/LobbyGUI.cs",
                siteToken: "private void OnRunningGameJoinResolved(",
                fallbackToken: "response.HostSteamId != lobby.GetLobbyOwner().m_SteamID)",
                description: "A running-join response changes the lobby screen only while a join is pending, for the exact current lobby, this player's own actor and the exact lobby owner as host; any other response is ignored. The transport judges the response's sender and attempt before it raises the event.");

            // CombatSync (opcode 29) and WGODestroy (opcode 21): the first per-opcode field
            // manifests. The ids below name every transport, admission, handler and
            // adapter site of the two lanes; who may author each sub-type is the route
            // table pinned by CombatSyncWireVocabulary.
            Add(entries, "network.combat-sync.broadcast", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.CombatSyncFrameField },
                new[] { StateOwnershipKind.Campaign, StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.cs",
                siteToken: "BroadcastCombatSync(byte[] payload,",
                fallbackToken: "public bool BroadcastCombatSync(byte[] payload, Func<bool> isStillCurrent,",
                description: "Peer-authored combat frames and the host's mob target go to every admitted remote peer under the funnel's world and lobby pin; the callback-final overload also rechecks the caller's proof before each peer.");
            Add(entries, "network.combat-sync.send-to-host", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.CombatSyncFrameField },
                new[] { StateOwnershipKind.Campaign, StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.cs",
                siteToken: "SendCombatSyncToHost(byte[] payload",
                fallbackToken: "public bool SendCombatSyncToHost(byte[] payload, Func<bool> isStillCurrent)",
                description: "Story-spawner requests, drop claims and object-death requests travel only to the session host; the callback-final overload refuses a stale proof.");
            Add(entries, "network.combat-sync.send-to-peer", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.CombatSyncFrameField },
                new[] { StateOwnershipKind.Campaign, StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.cs",
                siteToken: "SendCombatSyncToPeer(CSteamID peer, byte[] payload",
                fallbackToken: "return SendBinary(peer, w.ToArray(),",
                description: "The host answers one claimant with a drop-claim or object-death decision instead of announcing it to the lobby.");
            Add(entries, "network.combat-sync.dispatch", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.CombatSyncFrameField },
                new[] { StateOwnershipKind.Campaign, StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.cs",
                siteToken: "private void HandleCombatSyncMessage(",
                fallbackToken: "HandleSyncPayload(senderID, ref reader, OnCombatSyncReceived)",
                description: "A length-prefixed combat payload with bytes left over is dropped before any subscriber and logged through the shared malformed-frame throttle.");
            Add(entries, "authority.combat-sync.receive-entry", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.CombatSyncFrameField },
                new[] { StateOwnershipKind.Campaign, StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Gameplay/CombatSync.cs",
                siteToken: "private void OnCombatSyncReceived(CSteamID senderID, byte[] payload)",
                fallbackToken: "RunWithSyncSequenceOperation(() => OnCombatSyncReceivedCore(senderID, payload));",
                description: "The receive runs inside the lane's sequence operation so a stale subscriber or replaced world cannot reach a handler.");
            Add(entries, "authority.combat-sync.receive-route", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.CombatSyncFrameField },
                new[] { StateOwnershipKind.Campaign, StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Gameplay/CombatSync.cs",
                siteToken: "private void OnCombatSyncReceivedCore(CSteamID senderID, byte[] payload)",
                fallbackToken: "if (!CombatReceivePolicy.Admits(route, IsHost, senderIsHost))",
                description: "Version, sub-type and the route table decide who may author each sub-type before a body byte is read: eight are written by any peer and applied with no host decision, three only by the host, four only to the host, one is refused.");
            Add(entries, "network.combat-sync.field-batch-send", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.CombatSyncFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Multiplayer/Gameplay/CombatSync.cs",
                siteToken: "private void FlushWgoFieldUpdates(",
                fallbackToken: "queue.CommitBatch(wgoFieldBatchBuffer);",
                description: "Queued hp, durability and progress values leave the queue only after the broadcast returned; a refused or missing transport keeps them for the next tick.");
            Add(entries, "network.combat-sync.drop-create-capture", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.CombatSyncFrameField, StateOwnershipSurface.ItemField },
                new[] { StateOwnershipKind.Campaign, StateOwnershipKind.ContextualSplit },
                StateBoundaryFallback.RejectAndReport, recurses: true,
                file: "Multiplayer/Gameplay/CombatSync.cs",
                siteToken: "internal void NotifyLocalDropCreated(",
                fallbackToken: "if (drop.res.is_tech_point) return;",
                description: "A local drop is serialized in the campaign-world item context and handed to a send that refuses empty or oversized (over 262144 characters) Item JSON; a technology point never travels, so technology points stay with the killer.");
            Add(entries, "network.combat-sync.drop-collect-send", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.CombatSyncFrameField },
                new[] { StateOwnershipKind.Campaign, StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Gameplay/CombatSync.cs",
                siteToken: "internal void NotifyLocalDropCollected(",
                fallbackToken: "!IsValidDropNetId(netId))",
                description: "A collect is announced after the local pickup with the drop's session net id; the claim round, not this frame, decides who may pick up.");
            Add(entries, "network.combat-sync.drop-position-send", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.CombatSyncFrameField },
                new[] { StateOwnershipKind.Campaign, StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Gameplay/CombatSync.cs",
                siteToken: "private void SendDropPositionEvent(",
                fallbackToken: "string.IsNullOrEmpty(itemId)",
                description: "A moved drop is announced with its net id and new position, at most sixteen per tick.");
            Add(entries, "network.combat-sync.hit-reaction-send", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.CombatSyncFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Gameplay/CombatSync.cs",
                siteToken: "internal void SendWgoHitReactionEvent(",
                fallbackToken: "WgoEffectAdmissionPolicy.TryNormalizeDamageDirection(damageDirection, out damageDirection)",
                description: "A hit reaction is presentation only; a non-finite or out-of-domain direction is never sent.");
            Add(entries, "network.combat-sync.death-animation-send", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.CombatSyncFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Gameplay/CombatSync.DeathClaims.cs",
                siteToken: "internal void SendWgoDeathAnimationEvent(",
                fallbackToken: "CombatDeathFrameCodec.Write(bw, wgoUniqueId, wgoObjId, binding);",
                description: "The sender of a death animation is the claimant of that object state; the frame names the unique id and object id and carries no claimant. From revision 66 it also carries a binding flag, with the attempt and host revision of the granted run when bound.");
            Add(entries, "network.combat-sync.mob-target-send", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.CombatSyncFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Gameplay/CombatSync.MobTargets.cs",
                siteToken: "private void SendMobTarget(",
                fallbackToken: "if (mobSession == null || NextSequence == uint.MaxValue) return;",
                description: "Only the host selects and sends a mob target, pinned to the admitted lobby and epoch.");
            Add(entries, "network.combat-sync.story-spawner-send", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.CombatSyncFrameField },
                new[] { StateOwnershipKind.Campaign, StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Gameplay/CombatSync.Spawners.cs",
                siteToken: "private void RequestStorySpawner(",
                fallbackToken: "pendingStorySpawners.Count >= 16",
                description: "A member asks the host to restart a tutorial spawner by its authored tag, spawner id and position; at most sixteen requests wait and each is retried for five seconds.");
            Add(entries, "network.combat-sync.drop-claim-frame", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.CombatSyncFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Gameplay/CombatSync.DropClaims.cs",
                siteToken: "private byte[] ClaimFrame(",
                fallbackToken: "writer.Write(attempt); writer.Write((ushort)ids.Count);",
                description: "The claim request, result and cancel share one header: attempt, then one to four sane claim ids.");
            Add(entries, "network.combat-sync.object-death-frame", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.CombatSyncFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Gameplay/CombatSync.ObjectDeaths.cs",
                siteToken: "private byte[] ObjectDeathFrame(",
                fallbackToken: "if (!writeBody(bodyWriter))",
                description: "The request and decision bodies are validated before the shared combat sequence is reserved, so a refused field consumes no sequence.");
            Add(entries, "network.combat-sync.shared-work-delta-send", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.CombatSyncFrameField },
                new[] { StateOwnershipKind.Campaign, StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Multiplayer/Gameplay/CombatSync.SharedWork.cs",
                siteToken: "private bool SendSharedWorkDelta(",
                fallbackToken: "SendCombatSyncToHost(payload,",
                description: "A member sends only a bounded work delta for its captured object identity and incarnation; a refused transport keeps the ledger work and consumes no work sequence.");
            Add(entries, "network.combat-sync.shared-work-hp-send", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.CombatSyncFrameField },
                new[] { StateOwnershipKind.Campaign, StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Multiplayer/Gameplay/CombatSync.SharedWork.cs",
                siteToken: "private void BroadcastSharedWorkHp(",
                fallbackToken: "BroadcastCombatSync(CombatPayload(SubSharedWorkHp, sequence, body),",
                description: "The host broadcasts a bounded canonical HP frame and contributor acknowledgements only for tracked shared ordinary objects.");
            Add(entries, "network.combat-sync.dismantle-delta-send", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.CombatSyncFrameField },
                new[] { StateOwnershipKind.Campaign, StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Multiplayer/Gameplay/CombatSync.Dismantle.cs",
                siteToken: "private bool TrySendDismantleWork(",
                fallbackToken: "SendCombatSyncToHost(payload,",
                description: "A member sends only its next bounded timed-removal work delta after the native action spends that member's own tool and energy.");
            Add(entries, "network.combat-sync.dismantle-state-send", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.CombatSyncFrameField },
                new[] { StateOwnershipKind.Campaign, StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Multiplayer/Gameplay/CombatSync.Dismantle.cs",
                siteToken: "internal void BroadcastDismantleState(",
                fallbackToken: "BroadcastCombatSync(CombatPayload(SubDismantleState, sequence, body),",
                description: "The host broadcasts only its current timed-removal state, shared progress and bounded work acknowledgements.");
            Add(entries, "network.combat-sync.hp-change-receive", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.CombatSyncFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Multiplayer/Gameplay/CombatSync.cs",
                siteToken: "private void HandleWgoHpChange(",
                fallbackToken: "!WgoFieldUpdatePolicy.AllowsHpWithinMax(appliedHp, GetWgoMaxHp(wgo))",
                description: "Any peer's health value is applied to a living non-player object after normalization; a member's value above the target's maximum is refused (2026-10-28), a zero reaches only an object without a health component, and no host decision exists.");
            Add(entries, "network.combat-sync.durability-receive", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.CombatSyncFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Multiplayer/Gameplay/CombatSync.cs",
                siteToken: "private void HandleWgoDurabilityChange(",
                fallbackToken: "WgoFieldUpdatePolicy.TryNormalizeDurability(",
                description: "Any peer's durability is clamped to [0, 1] and applied to a living non-player object with no host decision.");
            Add(entries, "network.combat-sync.progress-receive", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.CombatSyncFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Multiplayer/Gameplay/CombatSync.cs",
                siteToken: "private void HandleWgoProgressChange(",
                fallbackToken: "WgoFieldUpdatePolicy.TryNormalizeProgress(",
                description: "Any peer's work progress is clamped to [0, 1], passed through the shared work-indicator clamp and applied with no host decision.");
            Add(entries, "network.combat-sync.hit-reaction-receive", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.CombatSyncFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Gameplay/CombatSync.cs",
                siteToken: "private void HandleWgoHitReaction(",
                fallbackToken: "WgoEffectAdmissionPolicy.TryNormalizeDamageDirection(",
                description: "A hit reaction replays the sender's strike animation on a living non-player object; it changes no saved state.");
            Add(entries, "network.combat-sync.death-animation-receive", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.CombatSyncFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Multiplayer/Gameplay/CombatSync.cs",
                siteToken: "private void HandleWgoDeathAnimation(",
                fallbackToken: "if (!AdmitIncomingDeathClaim(",
                description: "Only an admitted sender claim reaches the fixed tie order; a winning claim settles shared object death and suppresses this game's duplicate drops and rewards.");
            Add(entries, "network.combat-sync.drop-create-receive", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.CombatSyncFrameField, StateOwnershipSurface.ItemField },
                new[] { StateOwnershipKind.Campaign, StateOwnershipKind.ContextualSplit },
                StateBoundaryFallback.RejectAndReport, recurses: true,
                file: "Multiplayer/Gameplay/CombatSync.DropCreate.cs",
                siteToken: "private void HandleDropCreate(",
                fallbackToken: "DropItemClaimPolicy.TryAdmitForWorld(",
                description: "Any peer's drop is materialized after the net id, coordinates and Item JSON validate in the campaign-world item context; technology points are ignored, the native drop is predicted from this machine and verified (a dark-curse organ lands as its replacement when this player has the flag), what the native drop would destroy, run a script on, split into several drops or swap for a worker is refused, and a known net id is never redirected.");
            Add(entries, "network.combat-sync.drop-create-item-decode", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.CombatSyncFrameField, StateOwnershipSurface.ItemField },
                new[] { StateOwnershipKind.Campaign, StateOwnershipKind.ContextualSplit },
                StateBoundaryFallback.RejectAndReport, recurses: true,
                file: "Multiplayer/Gameplay/CombatSync.cs",
                siteToken: "private static bool TryDeserializeDropItem(",
                fallbackToken: "item.value != expectedValue",
                description: "The Item JSON is bounded to 262144 characters, decoded through the bounded campaign-world item gate and must agree with the frame's item id and value; no producer or debit operation is checked.");
            Add(entries, "network.combat-sync.drop-collect-receive", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.CombatSyncFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Multiplayer/Gameplay/CombatSync.cs",
                siteToken: "private void HandleDropCollect(",
                fallbackToken: "if (!DropCollectAdmission.Applies(admission))",
                description: "On the host, ordinary non-floor collects require the current admitted requester to hold a claim matching the exact live drop and item, then recheck the peer, session and target and record its collect receipt before pinned removal; an exact live carry-class target has the narrow no-claim exception. Dungeon floor drops use the separate floor-registry collection path. Members preserve canonical handling because they cannot read the host claim book, and remove only the exactly bound drop. Gerry's shared shovel receipt runs only after a settled remote collection.");
            Add(entries, "network.combat-sync.drop-position-receive", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.CombatSyncFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Gameplay/CombatSync.cs",
                siteToken: "private void HandleDropPosition(",
                fallbackToken: "!WgoFieldUpdatePolicy.IsFiniteValue(x) ||",
                description: "Any peer's drop position moves the exactly bound drop here after the coordinates prove finite.");
            Add(entries, "network.combat-sync.mob-target-receive", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.CombatSyncFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Gameplay/CombatSync.MobTargets.cs",
                siteToken: "private void HandleMobTarget(",
                fallbackToken: "MobTargetPolicy.AcceptsEnvelope(sender.m_SteamID, mobSession.HostSteamId,",
                description: "A mob target is accepted only from the bound session host, for the admitted lobby and epoch, a monotonic sequence, a living mob of that object id and a current candidate in the mob's zone.");
            Add(entries, "network.combat-sync.story-spawner-receive", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.CombatSyncFrameField },
                new[] { StateOwnershipKind.Campaign, StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Gameplay/CombatSync.Spawners.cs",
                siteToken: "private void HandleStorySpawner(",
                fallbackToken: "!IsTutorialSpawner(spawner)",
                description: "The host restarts a tutorial spawner only for a remote member with NPC visual authority, an exactly resolved authored spawner and an increasing per-spawner, per-origin sequence.");
            Add(entries, "network.combat-sync.drop-claim-request-receive", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.CombatSyncFrameField },
                new[] { StateOwnershipKind.Campaign, StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Gameplay/CombatSync.DropClaims.cs",
                siteToken: "private void HandleDropClaimRequest(",
                fallbackToken: "hostDropClaimRound.Withdraw(senderID.m_SteamID, attempt);",
                description: "The host admits a claim only from a non-host member with a nonzero attempt, one to four sane ids, a positive value and finite coordinates; it resolves its own drop by those ids, requires the item id and value to match, and queues the claim for the next round.");
            Add(entries, "network.combat-sync.drop-claim-result-receive", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.CombatSyncFrameField },
                new[] { StateOwnershipKind.Campaign, StateOwnershipKind.SessionRuntime, StateOwnershipKind.Character },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Multiplayer/Gameplay/CombatSync.DropClaims.cs",
                siteToken: "private void HandleDropClaimResult(",
                fallbackToken: "if (flag > 1 || reader.BaseStream.Position != reader.BaseStream.Length) return;",
                description: "A result is taken only from the lobby owner for the claimant's own pending attempt; a grant collects the drop into the claimant's own inventory.");
            Add(entries, "network.combat-sync.drop-claim-cancel-receive", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.CombatSyncFrameField },
                new[] { StateOwnershipKind.Campaign, StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Gameplay/CombatSync.DropClaims.cs",
                siteToken: "private void HandleDropClaimCancel(",
                fallbackToken: "hostDropClaims.CancelUnawarded(senderID.m_SteamID, attempt,",
                description: "A cancel releases only the sender's own unawarded claim on a drop the host resolves itself.");
            Add(entries, "network.combat-sync.drop-claim-decline-receive", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.CombatSyncFrameField },
                new[] { StateOwnershipKind.Campaign, StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Gameplay/CombatSync.DropClaims.cs",
                siteToken: "private void HandleDropClaimDecline(",
                fallbackToken: "book.TryDeclineGrant(senderID.m_SteamID, attempt, canonical, session);",
                description: "A decline releases only the sender's own granted claim of this attempt in this session, and the release is recorded first (d-drop3); the timer stays the fallback.");
            Add(entries, "network.combat-sync.object-death-request-receive", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.CombatSyncFrameField },
                new[] { StateOwnershipKind.Campaign, StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Gameplay/CombatSync.ObjectDeaths.cs",
                siteToken: "private void HandleObjectDeathRequest(",
                fallbackToken: "if (!IsHost || !CheckSequence(reader, senderID))",
                description: "Only the host accepts a sequenced request; bounded decoding and the coordinator bind the claimant, current session and exact host-side object state before queuing a round entry.");
            Add(entries, "network.combat-sync.object-death-decision-receive", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.CombatSyncFrameField },
                new[] { StateOwnershipKind.Campaign, StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Gameplay/CombatSync.ObjectDeaths.cs",
                siteToken: "private void HandleObjectDeathDecision(",
                fallbackToken: "!SteamP2PManager.IsExactCurrentLobbyOwner(senderID)",
                description: "A member accepts a sequenced decision only from the exact current lobby owner; the coordinator applies it only to that member's pending attempt and still-current target.");
            Add(entries, "network.combat-sync.shared-work-delta-receive", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.CombatSyncFrameField },
                new[] { StateOwnershipKind.Campaign, StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Gameplay/CombatSync.SharedWork.cs",
                siteToken: "internal void HandleSharedWorkDelta(",
                fallbackToken: "sharedWorkSum.Apply(delta, senderID.m_SteamID,",
                description: "Only the host sums a member's bounded delta once after sequence, active-session and exact host-resolved shared-target checks.");
            Add(entries, "network.combat-sync.shared-work-hp-receive", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.CombatSyncFrameField },
                new[] { StateOwnershipKind.Campaign, StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Multiplayer/Gameplay/CombatSync.SharedWork.cs",
                siteToken: "internal void HandleSharedWorkHp(",
                fallbackToken: "ApplyRemoteState(() => wgo.hp = written);",
                description: "A member accepts canonical HP only from the exact current host for the same session incarnation and object id; it projects the member's own unconfirmed work locally.");
            Add(entries, "network.combat-sync.dismantle-delta-receive", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.CombatSyncFrameField },
                new[] { StateOwnershipKind.Campaign, StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Gameplay/CombatSync.Dismantle.cs",
                siteToken: "internal void HandleDismantleDelta(",
                fallbackToken: "sync.TryAdmitDismantleDelta(frame.Uid, frame.Incarnation, senderID.m_SteamID,",
                description: "Only the host accepts a member's bounded removal delta after actor membership, target incarnation, per-member work sequence and amount validation.");
            Add(entries, "network.combat-sync.dismantle-state-receive", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.CombatSyncFrameField },
                new[] { StateOwnershipKind.Campaign, StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Multiplayer/Gameplay/CombatSync.Dismantle.cs",
                siteToken: "internal void HandleDismantleState(",
                fallbackToken: "!SteamP2PManager.IsExactCurrentLobbyOwner(senderID)",
                description: "A member mirrors state and progress only from the exact current host and only while the target's object incarnation still matches.");
            Add(entries, "authority.combat-sync.drop-claim-round", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.CombatSyncFrameField },
                new[] { StateOwnershipKind.Campaign, StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Gameplay/CombatSync.DropClaims.cs",
                siteToken: "private bool AdmitDropClaimRoundEntry(",
                fallbackToken: "if (entry.Local != null) return CanAwardClaim(entry.Local);",
                description: "A queued claim reaches the table only if its session, drop lifetime, requester membership token and host drop object are unchanged; contenders for one drop are ranked by the shared tie-break and the first valid pickup holds it.");
            Add(entries, "authority.combat-sync.drop-claim-award", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.CombatSyncFrameField },
                new[] { StateOwnershipKind.Campaign, StateOwnershipKind.SessionRuntime, StateOwnershipKind.Character },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Multiplayer/Gameplay/CombatSync.DropClaims.cs",
                siteToken: "private bool ApplyAcceptedDropAward(",
                fallbackToken: "if (!CanAwardClaim(claim)) return false;",
                description: "The award is the claimant's own native pickup into its own inventory, applied only while the claim state and inventory capacity are current.");
            Add(entries, "authority.combat-sync.object-death-request", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.CombatSyncFrameField },
                new[] { StateOwnershipKind.Campaign, StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Gameplay/ObjectDeathCoordinator.cs",
                siteToken: "internal void OnRequest(",
                fallbackToken: "(target = port.ResolveTarget(uniqueId, objId)) != null",
                description: "The host queues only a current member's bounded claim for an exact ordinary object it resolves in the same session; duplicate attempts are answered consistently and cannot redirect to another object state.");
            Add(entries, "authority.combat-sync.object-death-decision", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.CombatSyncFrameField },
                new[] { StateOwnershipKind.Campaign, StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Multiplayer/Gameplay/ObjectDeathCoordinator.cs",
                siteToken: "internal ObjectDeathClaimResult OnDecision(",
                fallbackToken: "pending.Actor != port.LocalSteamId",
                description: "A host decision changes only this client's matching local claim while its session and captured object target remain current; a loss keeps shared object health at zero under the guarded remote-apply boundary.");
            Add(entries, "authority.combat-sync.object-death-session", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.CombatSyncFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Multiplayer/Gameplay/CombatSync.ObjectDeaths.cs",
                siteToken: "private bool IsObjectDeathSessionCurrent(",
                fallbackToken: "!ReferenceEquals(current, expected)",
                description: "A delayed request, decision or native callback remains valid only for the exact current actor-operation session and lobby host binding.");
            Add(entries, "authority.combat-sync.object-death-target", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.CombatSyncFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Multiplayer/Gameplay/CombatSync.ObjectDeaths.cs",
                siteToken: "private static bool IsObjectDeathTargetCurrent(",
                fallbackToken: "sync.ObjectDeaths.IsTargetLifetimeCurrent(",
                description: "A death decision can reach campaign state only while the captured WGO, object id, save, world roots and opaque object-state lifetime receipt still name the same target.");
            Add(entries, "authority.combat-sync.shared-progression-receipt", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.CombatSyncFrameField, StateOwnershipSurface.PlayerGameResParameter },
                new[] { StateOwnershipKind.Character },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Multiplayer/Gameplay/CombatSync.cs",
                siteToken: "private static void TryRecordSharedProgressionCollectorReceipt(",
                fallbackToken: "personal.GetParam(SharedCemeteryShovelReceiptId, 0f) >= 0.5f ||",
                description: "The collector records the character-owned receipt for the shared Gerry shovel once the item is in its own inventory.");
            Add(entries, "authority.combat-sync.shared-progression-grant", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.CombatSyncFrameField, StateOwnershipSurface.PlayerGameResParameter },
                new[] { StateOwnershipKind.Campaign, StateOwnershipKind.Character },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Multiplayer/Gameplay/CombatSync.cs",
                siteToken: "private static void EnsureSharedProgressionDrop(",
                fallbackToken: "SharedProgressionRewardReceiptPolicy.Decide(",
                description: "A peer's collect of the exact shovel item grants the receiving character one shovel and its receipt, once; an existing shovel is adopted and a recorded receipt suppresses a second copy.");
            Add(entries, "authority.combat-sync.remote-death-drop-gate", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.CombatSyncFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Patches/Online/Gameplay/CombatSyncPatches.cs",
                siteToken: "internal static bool DropItems_RemoteDeath_Prefix(",
                fallbackToken: "RemoteDeathDropPolicy.MayDrop(",
                description: "A recorded remote death drops nothing here: the claimant's drops reach every game through the drop channel, so a mob's drops exist once.");
            Add(entries, "authority.combat-sync.remote-death-player-reward-gate", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.CombatSyncFrameField, StateOwnershipSurface.PlayerGameResParameter },
                new[] { StateOwnershipKind.Character },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Patches/Online/Gameplay/CombatSyncPatches.cs",
                siteToken: "internal static bool AddToParams_GameRes_RemoteDeath_Prefix(",
                fallbackToken: "RemoteDeathDropPolicy.MayApplyPlayerReward(",
                description: "While a recorded remote death's activity runs, this game's player takes no parameter award: technology points and rewards belong to the claimant.");
            Add(entries, "authority.combat-sync.remote-death-work-reward-gate", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.CombatSyncFrameField },
                new[] { StateOwnershipKind.Character },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Patches/Online/Gameplay/CombatSyncPatches.cs",
                siteToken: "internal static bool RewardForWork_Prefix(",
                fallbackToken: "RemoteDeathDropPolicy.MayAwardWork(",
                description: "A recorded remote death grants this game's player no work reward.");
            Add(entries, "network.wgo-destroy.decode", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.WgoDestroyFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Protocol/InlineFrameCodecs.cs",
                siteToken: "internal static bool TryReadWgoDestroy(",
                fallbackToken: "reader.Remaining != WgoDestroyFrameBytes",
                description: "Only the exact version-2 frame reaches the receive event: the version byte, a positive 64-bit unique id, a non-zero incarnation and a non-zero actor. The decoder refuses anything else, including the old nine-byte layout.");
            Add(entries, "network.wgo-destroy.dispatch", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.WgoDestroyFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.cs",
                siteToken: "private void HandleWGODestroyMessage(",
                fallbackToken: "OnWGODestroyReceived?.Invoke(senderID, uniqueId, incarnation, actorSteamId);",
                description: "A frame the decoder refuses is dropped before any subscriber and logged through the shared malformed-frame throttle.");
            Add(entries, "authority.wgo-destroy.receive", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.WgoDestroyFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/World/WGODestructionSync.cs",
                siteToken: "private void OnWGODestroyReceived(",
                fallbackToken: "if (!context.Host && !IsFromSessionHost(senderID, context.Session))",
                description: "The receiver captures its actor session, transport and world before callbacks; a client applies only from that captured session's host. The host admits a member's destroy only when the member is the actor it names, is admitted to this session and the host holds exactly the incarnation the frame names; a relayed destroy's actor must be the host or an admitted member. A destroy naming an older incarnation changes nothing. The exact current non-player target is verified, but no range rule limits a member's target.");
            Add(entries, "authority.wgo-destroy.apply", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.WgoDestroyFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Multiplayer/World/WGODestructionSync.cs",
                siteToken: "private void DestroyWGOLocally(",
                fallbackToken: "target != null && !target.is_player && target != MainGame.me.player",
                description: "The captured world/session is rechecked around lookup and observer callbacks, and a player avatar is never a destroy target. The host observes a member's edit; the replica suppresses the object's drop cascade because the initiator already announced those drops.");
            Add(entries, "authority.wgo-destroy.observe-member-edit", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.WgoDestroyFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.IgnoreAndReport, recurses: false,
                file: "Multiplayer/World/MemberWorldEditObserver.cs",
                siteToken: "internal static void ObserveDestroy(",
                fallbackToken: "string line = Capture(MemberWorldEditObservation.Destroy, senderID, target);",
                description: "Observed first (2026-10-28): the host logs one bounded line per peer per session for a member's destroy outside its reach and never refuses the edit.");
            Add(entries, "network.wgo-destroy.send-member", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.WgoDestroyFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.cs",
                siteToken: "internal bool TrySendWGODestroy(",
                fallbackToken: "if (uniqueId <= 0 || incarnation == 0U || actorSteamId == 0UL ||",
                description: "A member's destroy waits in the burst queue and reaches only its session host; the sender refuses a non-positive id, an unnamed incarnation or actor, and a stale caller proof.");
            Add(entries, "network.wgo-destroy.send-host", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.WgoDestroyFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.cs",
                siteToken: "internal bool TryBroadcastWGODestroy(",
                fallbackToken: "if (peers[i] != except && !SendBinary(peers[i], payload,",
                description: "The host's own destroys reach every admitted peer through the queue-aware broadcaster under the frozen caller proof.");
            Add(entries, "network.wgo-destroy.relay", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.WgoDestroyFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.cs",
                siteToken: "public void BroadcastWGODestroy(",
                fallbackToken: "public void BroadcastWGODestroy(long uniqueId, uint incarnation, ulong actorSteamId, CSteamID? except = null)",
                description: "The host relays an admitted member's destroy, with its incarnation and actor, to every admitted peer except the sender through the plain broadcaster, before applying it; it carries no caller-supplied currentness proof, only the funnel's world and lobby pin.");
            Add(entries, "network.wgo-destroy.send-legacy", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.WgoDestroyFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.cs",
                siteToken: "public void SendWGODestroy(",
                fallbackToken: "public void SendWGODestroy(long uniqueId, uint incarnation, bool toHost)",
                description: "An unreferenced legacy sender of the same nine bytes; no production caller sends through it.");

            // ---- SpawnSync, TechSync events, CampaignBodyCapacityIntent, FishingSync, WGOTransformSync (generated by S13c) ----
            Add(entries, "network.spawn-sync.send-to-host", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.SpawnSyncFrameField },
                new[] { StateOwnershipKind.Campaign, StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.cs",
                siteToken: "SendSpawnSyncToHost(byte[] payload",
                fallbackToken: "public bool SendSpawnSyncToHost(byte[] payload, Func<bool> isStillCurrent)",
                description: "A member's flow placement, replacement, building placement, cutscene actor, puff, interaction-event and preview requests reach only the session host; the callback-final overload refuses a stale caller proof.");
            Add(entries, "network.spawn-sync.broadcast", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.SpawnSyncFrameField },
                new[] { StateOwnershipKind.Campaign, StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.cs",
                siteToken: "BroadcastSpawnSync(byte[] payload,",
                fallbackToken: "public bool BroadcastSpawnSync(byte[] payload, Func<bool> isStillCurrent,",
                description: "The host's canonical frames reach every admitted remote peer under the funnel's world and lobby pin; the callback-final overload also rechecks the caller's proof before each peer.");
            Add(entries, "network.spawn-sync.preview-send-to-host", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.SpawnSyncFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.cs",
                siteToken: "SendSpawnPreviewToHost(byte[] payload)",
                fallbackToken: "if (!Multiplayer.SpawnSync.PeerSupportsBuildingPreview(hostID))",
                description: "A member's build-cursor preview goes unreliably to the host and only when the host advertises the preview capability; it carries no lane sequence.");
            Add(entries, "network.spawn-sync.preview-broadcast", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.SpawnSyncFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.cs",
                siteToken: "BroadcastSpawnPreview(",
                fallbackToken: "!Multiplayer.SpawnSync.PeerSupportsBuildingPreview(memberID)",
                description: "The host sends canonical previews and preview ends unreliably, one peer at a time, to the peers that advertise the preview capability.");
            Add(entries, "network.spawn-sync.dispatch", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.SpawnSyncFrameField },
                new[] { StateOwnershipKind.Campaign, StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.cs",
                siteToken: "private void HandleSpawnSyncMessage(",
                fallbackToken: "=> HandleSyncPayload(senderID, ref reader, OnSpawnSyncReceived);",
                description: "A length-prefixed spawn payload with bytes left over is dropped before any subscriber and logged through the shared malformed-frame throttle.");
            Add(entries, "authority.spawn-sync.receive-entry", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.SpawnSyncFrameField },
                new[] { StateOwnershipKind.Campaign, StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/World/SpawnSync.cs",
                siteToken: "private void OnSpawnSyncReceived(CSteamID senderID, byte[] payload)",
                fallbackToken: "RunWithSyncSequenceOperation(() => OnSpawnSyncReceivedCore(senderID, payload));",
                description: "The receive runs inside the lane's sequence operation so a stale subscriber or replaced world cannot reach a handler.");
            Add(entries, "authority.spawn-sync.receive-route", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.SpawnSyncFrameField },
                new[] { StateOwnershipKind.Campaign, StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/World/SpawnSync.cs",
                siteToken: "private void OnSpawnSyncReceivedCore(CSteamID senderID, byte[] payload)",
                fallbackToken: "if (onlineCoop == null || !onlineCoop.IsRemotePlayer(senderID))",
                description: "The sender must be a remote player of this world; version and sub-type then decide who may author the frame: ten sub-types are taken from the lobby owner only, ten are taken only by the host from a member.");
            Add(entries, "network.spawn-sync.host-spawn-send", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.SpawnSyncFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/World/SpawnSync.cs",
                siteToken: "internal void SendWgoSpawned(WorldGameObject wgo)",
                fallbackToken: "bw.Write(SubWgoSpawned);",
                description: "The host announces a settled spawn or a committed host placement by its serialized state, up to 4 MiB.");
            Add(entries, "network.spawn-sync.host-tavern-visitor-send", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.SpawnSyncFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/World/SpawnSync.cs",
                siteToken: "internal int SendLiveTavernVisitorsTo(CSteamID peer, Func<bool> isStillCurrent)",
                fallbackToken: "writer.Write(SubWgoSpawned);",
                description: "The host sends each live tavern visitor object once, in the spawn frame and under the incarnation it already holds, to the one peer being admitted; no other peer receives a frame, and at most sixteen objects go out per list.");
            Add(entries, "network.spawn-sync.host-replace-send", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.SpawnSyncFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/World/SpawnSync.cs",
                siteToken: "internal void SendWgoReplaced(long oldUniqueId, WorldGameObject newWgo)",
                fallbackToken: "bw.Write(SubWgoReplaced);",
                description: "The host announces a replacement of one world object by another by the new object's serialized state.");
            Add(entries, "network.spawn-sync.wgo-replace-request-send", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.SpawnSyncFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/World/SpawnSync.cs",
                siteToken: "internal void NotifyWgoReplaced(",
                fallbackToken: "writer.Write(SubWgoReplaceRequest);",
                description: "A member asks the host to make the replacement it just made locally, with the new object's serialized state; a replacement during a pending placement waits for the canonical id.");
            Add(entries, "network.spawn-sync.building-placement-request-send", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.SpawnSyncFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/World/SpawnSync.cs",
                siteToken: "private void SendBuildingPlacementRequest(PendingBuildingPlacement pending)",
                fallbackToken: "writer.Write(SubBuildingPlacementRequest);",
                description: "A member asks the host to canonicalize the building it just placed, under a temporary id, with the object's serialized state; the request is retried every two seconds until the host answers.");
            Add(entries, "network.spawn-sync.flow-placement-request-send", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.SpawnSyncFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/World/SpawnSync.cs",
                siteToken: "internal void RequestCanonicalFlowPlacement(",
                fallbackToken: "SubFlowPlacementRequest,",
                description: "A member whose flow placed a story object at a GD point asks the host to make the same placement, with the object's active state and whether its route completed.");
            Add(entries, "network.spawn-sync.cutscene-actor-request-send", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.SpawnSyncFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/World/SpawnSync.cs",
                siteToken: "private void FlushPendingCutsceneActorSpawns(float now)",
                fallbackToken: "writer.Write(SubCutsceneActorSpawnRequest);",
                description: "A member with NPC visual authority asks the host to create a story actor its flow spawned, with the actor's serialized state and active flag.");
            Add(entries, "network.spawn-sync.interaction-events-send", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.SpawnSyncFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/World/SpawnSync.cs",
                siteToken: "internal void NotifyInteractionEventsChanged(WorldGameObject wgo)",
                fallbackToken: ": SubInteractionEventsRequest;",
                description: "A member (request) or the host (canonical) sends a story object's queued interaction events, at most 64 of at most 256 characters.");
            Add(entries, "network.spawn-sync.puff-fx-send", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.SpawnSyncFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/World/SpawnSync.cs",
                siteToken: "internal bool NotifyLocalPuffFx(",
                fallbackToken: "SubPuffFxRequest,",
                description: "A member sends a smoke effect's bounds to the host and suppresses its own copy; the host replays and announces it, at most one per object every half second.");
            Add(entries, "network.spawn-sync.building-preview-send", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.SpawnSyncFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/World/SpawnSync.cs",
                siteToken: "private void SendLocalBuildingPreview(float now, bool? canBuild = null)",
                fallbackToken: ": SubBuildingPreviewRequest;",
                description: "A member sends its build-cursor pose at most every 0.08 s, with a 0.5 s heartbeat; the host sends its own as canonical.");
            Add(entries, "network.spawn-sync.wgo-json-capture", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.SpawnSyncFrameField },
                new[] { StateOwnershipKind.Campaign, StateOwnershipKind.ContextualSplit },
                StateBoundaryFallback.RejectAndReport, recurses: true,
                file: "Multiplayer/World/SpawnSync.cs",
                siteToken: "private bool TrySerializeWgo(WorldGameObject wgo, out string json)",
                fallbackToken: "byteCount > MaxSerializedWgoBytes",
                description: "A world object leaves only through the native serializable-object capture and only when its serialized state is non-empty and at most 4 MiB.");
            Add(entries, "network.spawn-sync.wgo-json-decode", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.SpawnSyncFrameField },
                new[] { StateOwnershipKind.Campaign, StateOwnershipKind.ContextualSplit },
                StateBoundaryFallback.RejectAndReport, recurses: true,
                file: "Multiplayer/World/SpawnSync.cs",
                siteToken: "private bool TryDeserializeWgo(byte[] jsonBytes, long expectedUid, string expectedObjId, out SerializableWGO serialized)",
                fallbackToken: "serialized.unique_id != expectedUid ||",
                description: "A serialized world object is decoded through the native boundary and must carry exactly the unique id and object id the frame names.");
            Add(entries, "authority.spawn-sync.wgo-install-gate", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.SpawnSyncFrameField },
                new[] { StateOwnershipKind.Campaign, StateOwnershipKind.ContextualSplit },
                StateBoundaryFallback.RejectAndReport, recurses: true,
                file: "Multiplayer/World/SpawnSync.cs",
                siteToken: "private static bool AdmitWgoInstall(SerializableWGO serialized, WorldGameObject target)",
                fallbackToken: "Ownership.NativeSerializableWgoBoundary.TryValidateTarget(target, out error)",
                description: "Every world object installed from a frame, canonical or requested, is validated for install and its target for replacement first; the check is structural and judges no owner.");
            Add(entries, "network.spawn-sync.wgo-spawned-receive", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.SpawnSyncFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/World/SpawnSync.cs",
                siteToken: "private void HandleWgoSpawned(BinaryReader reader, CSteamID senderID)",
                fallbackToken: "target.RestoreFromSerializedObject(serialized, existing == null)",
                description: "A member restores or creates the announced world object from the host's serialized state; it takes the frame only from the lobby owner.");
            Add(entries, "network.spawn-sync.wgo-replaced-receive", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.SpawnSyncFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/World/SpawnSync.cs",
                siteToken: "private void HandleWgoReplaced(BinaryReader reader, CSteamID senderID)",
                fallbackToken: "CaptureSenderSessionGuard(senderID, true, CaptureSyncSequenceOperation()));",
                description: "A member applies the host's replacement of one world object by another; it takes the frame only from the lobby owner.");
            Add(entries, "authority.spawn-sync.wgo-replace-request", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.SpawnSyncFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.IgnoreAndReport, recurses: false,
                file: "Multiplayer/World/SpawnSync.cs",
                siteToken: "private void HandleWgoReplaceRequest(",
                fallbackToken: "MemberWorldEditObserver.Write(replacementNote);",
                description: "A member's replacement of any world object is applied by the host, noted by the member-edit observer and announced to everyone (2026-10-28: observe first); the host checks the frame's shape and identity, not the member's reach.");
            Add(entries, "authority.spawn-sync.building-placement-request", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.SpawnSyncFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/World/SpawnSync.cs",
                siteToken: "private void HandleBuildingPlacementRequest(",
                fallbackToken: "!IsValidBuildingPlacement(serialized))",
                description: "The host rebuilds a member's placement under a canonical id from the member's serialized state after a shape check: a temporary id, a known non-NPC object definition, a finite position and a name within 256 characters. Since decision 75 the host decides a placement before the builder pays: it checks admission, the recipe, the zone and the footprint, reserves the footprint for a limited time, and refuses or refunds a placement it cannot create. Build permission is not checked (no unlock data is held for a builder).");
            Add(entries, "network.spawn-sync.building-placement-canonical", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.SpawnSyncFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/World/SpawnSync.cs",
                siteToken: "private void HandleCanonicalBuildingPlacement(",
                fallbackToken: "ApplyOriginBuildingPlacement(",
                description: "The placing member swaps its temporary id for the canonical one; every other member restores the object from the host's state; the frame is taken only from the lobby owner.");
            Add(entries, "authority.spawn-sync.flow-placement-request", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.SpawnSyncFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/World/SpawnSync.cs",
                siteToken: "private void HandleFlowPlacementRequest(",
                fallbackToken: "if (placement.RouteCompleted && !ownsRemoteCutscene)",
                description: "The host resolves its own object and GD point from the member's identity and tag and applies the placement; a completed route also needs the NPC visual authority, while the position and active flag need only a resolvable object. A placement without that authority is counted and logged within a bound and applied (decision D11).");
            Add(entries, "network.spawn-sync.flow-placement-canonical", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.SpawnSyncFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/World/SpawnSync.cs",
                siteToken: "private void HandleCanonicalFlowPlacement(",
                fallbackToken: "Could not apply canonical Flow placement",
                description: "A member places the object at the GD point the host names, only from the lobby owner.");
            Add(entries, "authority.spawn-sync.cutscene-actor-request", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.SpawnSyncFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/World/SpawnSync.cs",
                siteToken: "private void HandleCutsceneActorSpawnRequest(",
                fallbackToken: "!ownsRemoteCutscene ||",
                description: "The host creates or reuses a story actor only for a member with NPC visual authority and only for an NPC object definition, from the member's serialized state, under a canonical id. An existing NPC the host holds is overwritten with the member's state, counted and logged within a bound (decision D11).");
            Add(entries, "network.spawn-sync.cutscene-actor-canonical", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.SpawnSyncFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/World/SpawnSync.cs",
                siteToken: "private void HandleCanonicalCutsceneActorSpawn(",
                fallbackToken: "ApplyOriginCutsceneActorCanonicalId(",
                description: "The originating member remaps its local actor to the canonical id; every other member restores the actor from the host's state, only from the lobby owner.");
            Add(entries, "authority.spawn-sync.puff-fx-request", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.SpawnSyncFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/World/SpawnSync.cs",
                siteToken: "private void HandlePuffFxRequest(",
                fallbackToken: "state.OriginSteamId != senderID.m_SteamID",
                description: "The host replays a smoke effect only when the frame's origin is the sender and it resolves its own object of that object id; bounds are finite and at most 4096 wide.");
            Add(entries, "network.spawn-sync.puff-fx-canonical", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.SpawnSyncFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/World/SpawnSync.cs",
                siteToken: "private void HandleCanonicalPuffFx(",
                fallbackToken: "DrawPuffFxAtBounds(state.Bounds);",
                description: "A member draws the smoke the host announces, only from the lobby owner; it changes no saved state.");
            Add(entries, "authority.spawn-sync.interaction-events-request", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.SpawnSyncFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/World/SpawnSync.cs",
                siteToken: "private void HandleInteractionEventsRequest(",
                fallbackToken: "ApplyInteractionEvents(target, ref targetIdentity, state.Events)",
                description: "The host sets a story object's interaction events from a member's list only when its shared native UID, object ID and custom tag resolve to the same current WGO reference. A list that differs from the object's own is counted and logged within a bound and applied (decision D11).");
            Add(entries, "network.spawn-sync.interaction-events-canonical", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.SpawnSyncFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/World/SpawnSync.cs",
                siteToken: "private void HandleCanonicalInteractionEvents(",
                fallbackToken: "Could not resolve canonical interaction-event target",
                description: "A member sets the exact shared native WGO's interaction events to the host's list, only from the lobby owner; replacement during the redraw callback stops the write tail.");
            Add(entries, "authority.spawn-sync.building-preview-request", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.SpawnSyncFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/World/SpawnSync.cs",
                siteToken: "private void HandleBuildingPreviewRequest(",
                fallbackToken: "byte[] canonical = SerializeBuildingPreview(",
                description: "The host takes a preview as the sender's own (the origin is the sender), shows it as a marked preview object and relays it to everyone else; an NPC definition or an oversized pose is refused.");
            Add(entries, "network.spawn-sync.building-preview-canonical", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.SpawnSyncFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/World/SpawnSync.cs",
                siteToken: "private void HandleCanonicalBuildingPreview(",
                fallbackToken: "originSteamId == SteamUser.GetSteamID().m_SteamID",
                description: "A member shows the origin's preview only from the lobby owner and never one that names this game.");
            Add(entries, "authority.spawn-sync.building-preview-end", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.SpawnSyncFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/World/SpawnSync.cs",
                siteToken: "private void HandleBuildingPreviewEndRequest(",
                fallbackToken: "BroadcastCanonicalBuildingPreviewEnd(",
                description: "The host ends the sender's own preview and repeats the end three times to everyone else.");
            Add(entries, "authority.spawn-sync.identifier-bound", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.SpawnSyncFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/World/SpawnSync.MemberEdits.cs",
                siteToken: "private bool HasOversizeIdentifier(",
                fallbackToken: "SpawnSyncBounds.IsOversize(first)",
                description: "An object id, custom tag or GD point tag longer than 256 characters, which no frame the game writes carries, drops the frame before it changes anything; the refusal is counted and logged within a bound.");
            Add(entries, "authority.spawn-sync.placement-memory", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.SpawnSyncFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/World/SpawnSyncGuards.cs",
                siteToken: "internal bool Remember(\n            ulong sender, long temporaryId, long canonicalId,",
                fallbackToken: "if (entries.HasHighWater && temporaryId >= entries.HighWaterTemporaryId)",
                description: "The host retains at most 64 recent canonical placement records per sender plus a monotonic descending temporary-id floor. The floor rejects an unknown stale retry after its recent record is evicted; a retained accepted retry is answered only while its exact canonical target remains current, and a retired or refused record receives a terminal response. Peer release forgets that sender's floor and recent targets.");
            Add(entries, "authority.spawn-sync.member-edit-observed", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.SpawnSyncFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.IgnoreAndReport, recurses: false,
                file: "Multiplayer/World/SpawnSync.MemberEdits.cs",
                siteToken: "private void ObserveMemberPlacement(",
                fallbackToken: "memberPlacements.Record()",
                description: "A member's placement built from its own object, a placement of a story object without NPC authority, a rewrite of interaction events and an overwrite of an NPC the host holds are each counted and logged within a bound (the first sixteen, then each power of two) and still applied.");
            Add(entries, "network.tech-sync.event-send-to-host", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.TechSyncEventFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.cs",
                siteToken: "public void SendTechSyncToHost(byte[] payload)",
                fallbackToken: "public void SendTechSyncToHost(byte[] payload)",
                description: "An unreferenced legacy sender of a technology text event to the host; no production caller sends through it.");
            Add(entries, "network.tech-sync.event-broadcast", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.TechSyncEventFrameField },
                new[] { StateOwnershipKind.Campaign, StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.cs",
                siteToken: "public void BroadcastTechSyncUnlock(byte[] payload)",
                fallbackToken: "public void BroadcastTechSyncUnlock(byte[] payload)",
                description: "Every technology text event, from the host or from any member, goes to every admitted peer directly; a member's event is not relayed through the host.");
            Add(entries, "network.tech-sync.event-dispatch", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.TechSyncEventFrameField },
                new[] { StateOwnershipKind.Campaign, StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.cs",
                siteToken: "private void HandleTechSyncMessage(",
                fallbackToken: "length > TechSync.MaxLegacyEventBytes ||",
                description: "A text event is admitted only when it starts with c, t or p, is at most 16 KiB and comes from a remote peer of an enabled online session; a binary snapshot takes its own path.");
            Add(entries, "authority.tech-sync.event-receive", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.TechSyncEventFrameField },
                new[] { StateOwnershipKind.Campaign, StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Progression/TechSync.cs",
                siteToken: "private void OnTechSyncReceived(CSteamID senderID, byte[] payload)",
                fallbackToken: "!CanReceiveLegacyEventFrom(senderID)) return;",
                description: "The prefix selects one of seven exchanges, each admitted on the sender being a remote peer; no session or actor is checked for six of them. A craft id must name a craft definition, a technology's unlocked parents are noted and a presentation advance must name a technology or a tutorial popup.");
            Add(entries, "authority.tech-sync.legacy-event-admission", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.TechSyncEventFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Progression/TechSync.Snapshots.cs",
                siteToken: "internal bool CanReceiveLegacyEventFrom(CSteamID sender)",
                fallbackToken: "IsSyncEnabled && IsOnline && IsExpectedRemotePeer(sender)",
                description: "A text event proves only that some remote peer of an enabled online session sent the bytes.");
            Add(entries, "network.tech-sync.craft-unlock-send", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.TechSyncEventFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Progression/TechSync.cs",
                siteToken: "internal void BroadcastCraftUnlock(string craftId)",
                fallbackToken: "Encoding.UTF8.GetBytes(CraftUnlockPrefix + craftId));",
                description: "The native craft-unlock postfix of whichever peer ran it publishes the craft id, unless an aggregate technology presentation already covers it.");
            Add(entries, "network.tech-sync.tech-unlock-send", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.TechSyncEventFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Progression/TechSync.cs",
                siteToken: "internal void BroadcastTechUnlock(string techId)",
                fallbackToken: "Encoding.UTF8.GetBytes(TechUnlockPrefix + techId));",
                description: "The native technology-unlock postfix of whichever peer ran it publishes the technology id after the buyer paid locally.");
            Add(entries, "network.tech-sync.tech-reveal-send", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.TechSyncEventFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Progression/TechSync.RevealEvents.cs",
                siteToken: "internal void BroadcastTechReveal(GameSave save, string techId)",
                fallbackToken: "Encoding.UTF8.GetBytes(TechRevealPrefix + techId));",
                description: "A revealed hidden technology is published only when this game's save shows it revealed and visible.");
            Add(entries, "network.tech-sync.presentation-send", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.TechSyncEventFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Progression/TechSync.cs",
                siteToken: "internal void NotifyTechPopupOpened(",
                fallbackToken: "TechPresentationPrefix +",
                description: "A forced technology popup opened by this game asks the others to show the same popup; the technology id travels in base64.");
            Add(entries, "network.tech-sync.tutorial-send", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.TechSyncEventFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Progression/TechSync.cs",
                siteToken: "internal void BroadcastTutorialPresentation(string tutorialId)",
                fallbackToken: "Encoding.UTF8.GetBytes(TutorialPresentationPrefix + tutorialId));",
                description: "A tutorial window opened by a script asks the others to show it; the pause-menu controls pages are never sent.");
            Add(entries, "network.tech-sync.advance-send", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.TechSyncEventFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Progression/TechSync.cs",
                siteToken: "private void AnnouncePresentationAdvance(string presentationKind, string popupId)",
                fallbackToken: "Encoding.UTF8.GetBytes(PresentationAdvancePrefix + presentationKind + \"|\" + popupId));",
                description: "The host announces a confirmed shared popup to every machine, once per popup. A member's close is sent as a host command confirmation instead.");
            Add(entries, "authority.tech-sync.craft-unlock-receive", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.TechSyncEventFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Multiplayer/Progression/TechSync.cs",
                siteToken: "private void HandleCraftUnlockEvent(CSteamID senderID, string craftId)",
                fallbackToken: "MainGame.me.save.UnlockCraft(craftId);",
                description: "Every receiver, host or member, unlocks the named craft natively after a bounded-identifier check and only when the id names a craft or object-craft definition; an unknown id is refused, counted and logged within a bound. No host decision, session or actor check exists and the unlock reaches the host's save.");
            Add(entries, "authority.tech-sync.tech-unlock-receive", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.TechSyncEventFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Multiplayer/Progression/TechSync.cs",
                siteToken: "private void HandleTechUnlockEvent(CSteamID sender, string techId)",
                fallbackToken: "save.UnlockTech(techId);",
                description: "The host repeats the native technology unlock, with its perks and apply script, for any remote peer's known technology id, then broadcasts it. A parent that is not unlocked on the host is counted and logged and the unlock still applies, because story scripts unlock technologies without prerequisites; the price is the sender's own and is not checked. A member only remembers a popup hint.");
            Add(entries, "network.tech-sync.tech-unlock-hint", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.TechSyncEventFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Progression/TechSync.UnlockObservers.cs",
                siteToken: "private void QueueObservedTechUnlock(CSteamID sender, string techId)",
                fallbackToken: "techId.Length > 1024",
                description: "A member keeps an unlock event only as a popup hint, shown after a host snapshot confirms it; it installs nothing.");
            Add(entries, "authority.tech-sync.tech-reveal-receive", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.TechSyncEventFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Multiplayer/Progression/TechSync.RevealEvents.cs",
                siteToken: "private void HandleTechRevealEvent(CSteamID sender, string techId)",
                fallbackToken: "save.RevealHiddenTech(techId);",
                description: "A member reveals a known hidden technology natively only when the authoritative host sent it, and the host reveals one from an expected peer; a reveal the holder already has changes nothing. The reveal changes only reveal and visibility memberships and charges no one.");
            Add(entries, "network.tech-sync.presentation-receive", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.TechSyncEventFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Progression/TechSync.cs",
                siteToken: "private void HandleTechPresentation(string payload)",
                fallbackToken: "popup.Open(tech, null, true, false, showTechTreeAfter, true);",
                description: "A receiver opens the named technology as a callback-free popup after a flags and base64 check; no native mutation runs.");
            Add(entries, "network.tech-sync.tutorial-receive", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.TechSyncEventFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Progression/TechSync.cs",
                siteToken: "private void HandleTutorialPresentation(string tutorialId)",
                fallbackToken: "tutorial.Open(tutorialId, null);",
                description: "A receiver opens the named tutorial window without a callback; the id is at most 128 characters.");
            Add(entries, "authority.tech-sync.presentation-advance-receive", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.TechSyncEventFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Progression/TechSync.cs",
                siteToken: "private void HandlePresentationAdvance(CSteamID senderID, string body)",
                fallbackToken: "InvokeAndClearLocalPresentationCallback(TechPresentationKind);",
                description: "A remote acknowledgement of kind tech or tutorial runs the open popup owner's pending callback, which commits its unlock or reveal. The body names the kind and the popup's ID, and only the open popup with that ID is acknowledged. Either peer may own a popup, so any admitted peer may acknowledge one. A body naming neither kind, a kind-only body or a malformed ID is refused and counted; an acknowledgement for a popup this game has not got open, or for another popup, is counted and commits nothing.");
            Add(entries, "authority.tech-sync.advance-commit", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.TechSyncEventFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Multiplayer/Progression/TechSync.cs",
                siteToken: "private void ApplyPendingLocalTechUnlock()",
                fallbackToken: "save.RevealHiddenTech(techId);",
                description: "The popup's own game commits the technology unlock or reveal it started, then publishes the completed state; a pseudo technology commits nothing.");
            Add(entries, "network.campaign-body-capacity.intent-send", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.CampaignBodyCapacityIntentField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.CampaignBodyCapacity.cs",
                siteToken: "internal bool TrySendCampaignBodyCapacityIntent(",
                fallbackToken: "session.Role != ActorOperationSessionRole.Client)",
                description: "Only a client in the admitted state-receiver session sends a request, to the lobby owner, after the lobby, peer-compatibility and caller proofs hold.");
            Add(entries, "network.campaign-body-capacity.result-send", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.CampaignBodyCapacityIntentField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.CampaignBodyCapacity.cs",
                siteToken: "internal bool TrySendCampaignBodyCapacityResult(",
                fallbackToken: "target.m_SteamID != message.ActorSteamId || isStillCurrent == null ||",
                description: "Only the host sends a result, and only to the actor the result names.");
            Add(entries, "network.campaign-body-capacity.dispatch", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.CampaignBodyCapacityIntentField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.CampaignBodyCapacity.cs",
                siteToken: "private void HandleCampaignBodyCapacityIntent(",
                fallbackToken: "reader.Remaining != CampaignBodyCapacityIntentMessage.BodyBytes",
                description: "Only the exact 66-byte body reaches the decoder; a body the decoder refuses is dropped.");
            Add(entries, "authority.campaign-body-capacity.direction", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.CampaignBodyCapacityIntentField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.CampaignBodyCapacity.cs",
                siteToken: "bool directionValid = session.Role == ActorOperationSessionRole.Host",
                fallbackToken: "if (!directionValid || !message.IsValid ||",
                description: "The host takes only a request whose actor is the sender and not the host, in this lobby, host and epoch; a member takes only a result from the host for its own actor.");
            Add(entries, "network.campaign-body-capacity.encode", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.CampaignBodyCapacityIntentField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Progression/CampaignBodyCapacityIntentMessage.cs",
                siteToken: "internal byte[] Encode()",
                fallbackToken: "writer.Write((byte)0);",
                description: "A message writes only when valid, exactly fourteen fields and 66 bytes, and a request carries no amount.");
            Add(entries, "network.campaign-body-capacity.decode", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.CampaignBodyCapacityIntentField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Progression/CampaignBodyCapacityIntentMessage.cs",
                siteToken: "internal static bool TryDecode(byte[] bytes,",
                fallbackToken: "if (reader.ReadByte() != 0) return false;",
                description: "The decoder refuses another version, a reserved byte that is not zero, trailing bytes, an unknown occurrence and a message whose kind-specific fields are not valid.");
            Add(entries, "authority.campaign-body-capacity.sender-admission", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.CampaignBodyCapacityIntentField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Patches/Online/Progression/CampaignBodyCapacityFlowProducerPatches.cs",
                siteToken: "internal sealed class AuthenticatedSenderAdmission",
                fallbackToken: "sender.m_SteamID != message.ActorSteamId ||",
                description: "A request is admitted only for a participating, compatibility-validated lobby member whose character resolves, in the host's accepted session.");
            Add(entries, "authority.campaign-body-capacity.host-intent", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.CampaignBodyCapacityIntentField, StateOwnershipSurface.PlayerGameResParameter },
                new[] { StateOwnershipKind.Campaign, StateOwnershipKind.Character },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Patches/Online/Progression/CampaignBodyCapacityFlowProducerPatches.cs",
                siteToken: "internal static void HandleHostIntent(",
                fallbackToken: "message.ExpectedRevision != revision",
                description: "The host resolves the named occurrence through its closed producer table, applies the +1 to its own character once per occurrence under a nonce receipt and a revision fence, and answers; the member names the occurrence but not the value, and the host does not check the occurrence against the story state.");
            Add(entries, "authority.campaign-body-capacity.host-result", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.CampaignBodyCapacityIntentField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Patches/Online/Progression/CampaignBodyCapacityFlowProducerPatches.cs",
                siteToken: "internal static void HandleHostResult(",
                fallbackToken: "pending.HasResult = true;",
                description: "A member keeps a result only for its own pending request of the same occurrence and uses it to resume its own flow continuation; it installs no campaign value.");
            Add(entries, "authority.campaign-body-capacity.producer-table", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.CampaignBodyCapacityIntentField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Progression/CampaignBodyCapacityProducerPolicy.cs",
                siteToken: "internal static bool TryGetOccurrenceSite(",
                fallbackToken: "case CampaignBodyCapacityOccurrence.NpcInquisitorNode15330_14745:",
                description: "Exactly two Inquisitor increments are approved, each of amount one; any other occurrence has no site and is refused.");
            Add(entries, "network.fishing-sync.broadcast", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.FishingSyncFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.cs",
                siteToken: "BroadcastFishingSync(byte[] payload,",
                fallbackToken: "public bool BroadcastFishingSync(byte[] payload, Func<bool> isStillCurrent) =>",
                description: "The host's fishing frames go to every admitted remote peer; the callback-final overload refuses a stale proof.");
            Add(entries, "network.fishing-sync.send-to-host", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.FishingSyncFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.cs",
                siteToken: "SendFishingSyncToHost(byte[] payload,",
                fallbackToken: "public bool SendFishingSyncToHost(byte[] payload, Func<bool> isStillCurrent)",
                description: "A member's report of a species it newly landed reaches only the session host, and only while the caller's proof is current.");
            Add(entries, "network.fishing-sync.dispatch", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.FishingSyncFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.cs",
                siteToken: "private void HandleFishingSyncMessage(",
                fallbackToken: "=> HandleSyncPayload(senderID, ref reader, OnFishingSyncReceived);",
                description: "A length-prefixed fishing payload with bytes left over is dropped before any subscriber and logged through the shared malformed-frame throttle.");
            Add(entries, "authority.fishing-sync.receive", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.FishingSyncFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Multiplayer/Gameplay/FishingSync.cs",
                siteToken: "private void OnFishingSyncReceived(CSteamID senderID, byte[] payload)",
                fallbackToken: "if (verdict != FishingFrameVerdict.Admit)",
                description: "Version and sub-type select the handler only after FishingSyncAdmission judges the sender: a client takes the host-authored sub-types from the bound host alone, the host takes a member's report from an admitted member that is not the host, and the last-bait sub-type from no one; a refusal changes nothing and is counted and logged within a bound.");
            Add(entries, "authority.fishing-sync.sender-admission", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.FishingSyncFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Gameplay/FishingSyncAdmission.cs",
                siteToken: "internal static FishingFrameVerdict Judge(",
                fallbackToken: "if (localIsHost) return FishingFrameVerdict.RefuseHostAuthoredAtHost;",
                description: "The route of each sub-type is one pure function of the sub-type and four facts: the host refuses the host-authored sub-types, a game that is not the host refuses the report, an unadmitted sender is refused and the report must not come from the bound host.");
            Add(entries, "authority.fishing-sync.last-bait-refused", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.FishingSyncFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Gameplay/FishingSyncAdmission.cs",
                siteToken: "internal static FishingFrameVerdict Judge(",
                fallbackToken: "case SubLastBaitSync:",
                description: "Nothing sends the last-bait sub-type, so every receiver refuses it and the last-bait lists stay each player's own.");
            Add(entries, "authority.fishing-sync.sender-facts", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.FishingSyncFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Gameplay/FishingSync.cs",
                siteToken: "private static FishingSenderFacts ReadSenderFacts(CSteamID sender)",
                fallbackToken: "SteamP2PManager.IsExactCurrentLobbyOwner(sender)",
                description: "The sender is read from the lobby: a remote player of this world, currently admitted (listed, not released, compatibility validated) and whether it is the exact lobby owner; a failed lookup describes nobody.");
            Add(entries, "network.fishing-sync.fish-caught-send", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.FishingSyncFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Gameplay/FishingSync.cs",
                siteToken: "internal void SendFishCaught(string fishId, string fishClearName)",
                fallbackToken: "bw.Write(SubFishCaught);",
                description: "Only the host reports a catch to everyone, with the fish ids and the fillet craft id derived from the clear name; a member's catch becomes a discovery report instead.");
            Add(entries, "network.fishing-sync.report-send", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.FishingSyncFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Gameplay/FishingSync.cs",
                siteToken: "internal bool SendFishDiscoveryReport(string fishId, string fishClearName)",
                fallbackToken: "bw.Write(SubFishDiscoveryReport);",
                description: "A member reports the discovery and species its own catch just added to its lists to the session host, in the catch report's layout, under a sequence reserved from the current lease; it says them again, a few at a time and with a growing wait, while the host's snapshot lacks them.");
            Add(entries, "network.fishing-sync.discovery-capture", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.FishingSyncFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Gameplay/FishingSync.cs",
                siteToken: "protected override byte[] CaptureSnapshot(out string fingerprint)",
                fallbackToken: "bw.Write(SubFishDiscoverySync);",
                description: "The host's periodic fish knowledge lists the first 64 known fishes and 64 clear names of its campaign save, which holds every player's reported species.");
            Add(entries, "network.fishing-sync.fish-caught-receive", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.FishingSyncFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Multiplayer/Gameplay/FishingSync.cs",
                siteToken: "private void HandleFishCaught(BinaryReader reader, CSteamID senderID, byte subType,",
                fallbackToken: "if (!IsAtEndOfFrame(reader))",
                description: "A catch report is read and logged only when its bounded frame ends exactly and its pinned receiver context still accepts the staged sequence.");
            Add(entries, "network.fishing-sync.discovery-receive", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.FishingSyncFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Multiplayer/Gameplay/FishingSync.cs",
                siteToken: "private void HandleFishDiscoverySync(BinaryReader reader, CSteamID senderID,",
                fallbackToken: "if (!IsAtEndOfFrame(reader))",
                description: "A member reads the complete bounded list first, refuses a list above 64 entries or a frame with trailing bytes, stages catalog results, then commits its sequence only while the pinned receiver context remains current before appending discoveries.");
            Add(entries, "network.fishing-sync.report-receive", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.FishingSyncFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Multiplayer/Gameplay/FishingSync.cs",
                siteToken: "private void HandleFishDiscoveryReport(BinaryReader reader, CSteamID senderID,",
                fallbackToken: "if (!IsAtEndOfFrame(reader))",
                description: "The host reads a complete bounded member report before catalog checks, then commits its staged sequence only while the pinned receiver context remains current before adding a valid discovery to the campaign lists and marking the snapshot dirty.");
            Add(entries, "authority.fishing-sync.report-admission", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.FishingSyncFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Gameplay/FishingSyncAdmission.cs",
                siteToken: "internal static FishReportVerdict JudgeReport(",
                fallbackToken: "if (!IsRealDiscovery(discovery, catalog)) return FishReportVerdict.RefuseNotKnownFish;",
                description: "A report is kept only when it names a reservoir, a distance that reservoir offers and a fish the game defines, with strings no longer than the game writes; an empty, mismatched or overlong report is refused.");
            Add(entries, "authority.fishing-sync.fish-catalog", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.FishingSyncFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Gameplay/FishingSyncCatalog.cs",
                siteToken: "public bool IsFish(string nameWithoutQualitySuffix)",
                fallbackToken: "ItemDefinition.StaticGetNameWithoutQualitySuffix(fish.item_id) == nameWithoutQualitySuffix",
                description: "A fish is a species of the game's own fish definitions by its item id without the quality suffix, which is what a catch writes into the clear list and into the third part of a discovery.");
            Add(entries, "network.wgo-transform.broadcast", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.WgoTransformFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.cs",
                siteToken: "BroadcastWGOTransformSync(byte[] payload,",
                fallbackToken: "internal bool BroadcastWGOTransformSync(byte[] payload, Func<bool> isStillCurrent,",
                description: "The host's transform batches go to every admitted peer unreliably; the callback-final overload refuses a stale proof.");
            Add(entries, "network.wgo-transform.dispatch", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.WgoTransformFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.cs",
                siteToken: "private void HandleWGOTransformSyncMessage(",
                fallbackToken: "OnWGOTransformSyncReceived?.Invoke(senderID, payload, envelope);",
                description: "A length-prefixed transform payload with bytes left over is dropped before the subscriber; the world envelope travels with the payload so the receiver proves the sender's scope.");
            Add(entries, "network.wgo-transform.encode", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.WgoTransformFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Players/LiveWgoTransformFrame.cs",
                siteToken: "internal static byte[] Encode(uint sequence, IList<LiveWgoTransformEntry> entries)",
                fallbackToken: "int count = Math.Min(entries?.Count ?? 0, MaxEntries);",
                description: "At most 48 entries, each an object id and a position, are written after the version, the batch sequence and the count.");
            Add(entries, "network.wgo-transform.decode", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.WgoTransformFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Players/LiveWgoTransformFrame.cs",
                siteToken: "internal static bool TryDecode(byte[] payload, out uint sequence,",
                fallbackToken: "payload.Length != HeaderBytes + count * EntryBytes",
                description: "A frame of another version, with sequence zero, more than 48 entries or any length but exactly its entries is refused whole; an entry with a non-finite position is left out.");
            Add(entries, "authority.wgo-transform.broadcast-gate", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.WgoTransformFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Players/LiveWGOTransformSync.cs",
                siteToken: "private void BroadcastMovedObjects(object sequenceOperation)",
                fallbackToken: "if (onlineCoop == null || !onlineCoop.IsHost) return;",
                description: "Only the host publishes transforms, so a client's stationary copy can never pin a host-side scripted object.");
            Add(entries, "authority.wgo-transform.receive", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.WgoTransformFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Multiplayer/Players/LiveWGOTransformSync.cs",
                siteToken: "private void OnTransformSyncReceived(CSteamID senderID, byte[] payload,",
                fallbackToken: "if (onlineCoop.IsHost) return;",
                description: "A host never consumes a transform; a client takes a batch only for the lobby owner's proved world scope, skips an object it moved itself in the last 0.45 s and takes each object's position only from a newer batch.");
            Add(entries, "authority.wgo-transform.order", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.WgoTransformFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Players/LiveWgoTransformFrame.cs",
                siteToken: "internal bool TryTake(long uniqueId, uint sequence)",
                fallbackToken: "taken.Count >= MaxMarks",
                description: "A batch sets an object's position only when it is newer than the last one taken for that object, and at most 16384 objects are tracked per authenticated scope.");
            // ---- end of the S13c lane rows ----
            // ---- S13f lane rows: WeatherSync, WGOStateSync, DLCSync, WorkerSync and StoryItemRecord ----
            Add(entries, "network.weather-sync.broadcast", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.WeatherSyncFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.Weather.cs",
                siteToken: "public bool BroadcastWeatherSync(",
                fallbackToken: "session.Role != ActorOperationSessionRole.Host) return false;",
                description: "Only the host's session sends a weather frame: the snapshot must be inside the record's size bounds, the sender still current, and the session still bound after the writer is built.");
            Add(entries, "network.weather-sync.dispatch", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.WeatherSyncFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.Weather.cs",
                siteToken: "private void HandleWeatherSyncMessage(",
                fallbackToken: "length != reader.Remaining",
                description: "A weather frame from anyone but the bound host, with a length outside the record's bounds or bytes left over, is dropped before the payload is allocated; the payload then goes to each subscriber only while the receiver is still current.");
            Add(entries, "authority.weather-sync.sender-binding", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.WeatherSyncFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Environment/WeatherSync.cs",
                siteToken: "private bool TryGetAuthorizedSender(CSteamID sender, out ActorOperationSessionBinding binding)",
                fallbackToken: "sender.m_SteamID != binding.HostSteamId",
                description: "A client takes a weather frame only from the exact host its session is bound to, a lobby member whose compatibility is validated; a host takes none.");
            Add(entries, "authority.weather-sync.receive", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.WeatherSyncFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Environment/WeatherSync.cs",
                siteToken: "private void OnWeatherSyncReceived(CSteamID sender, byte[] payload)",
                fallbackToken: "=> ApplyWeather(sender, payload, null);",
                description: "The periodic receive path hands the payload to the same apply routine as a targeted baseline offer.");
            Add(entries, "authority.weather-sync.apply", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.WeatherSyncFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Multiplayer/Environment/WeatherSync.cs",
                siteToken: "private WeatherBaselineApplyResult ApplyWeather(CSteamID sender, byte[] payload, Func<bool> isStillReady)",
                fallbackToken: "if (snapshot.Sequence <= lastAppliedSequence)",
                description: "A weather snapshot is decoded against the session's lobby, host and epoch and applied only when newer than the last one applied; an older one leaves the current weather in place.");
            Add(entries, "network.wgo-state-sync.broadcast", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.WgoStateSyncFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.cs",
                siteToken: "public void BroadcastWGOStateSync(",
                fallbackToken: "=> BroadcastSyncPayload(Op.WGOStateSync, payload, except);",
                description: "The host's snapshot or transfer envelope goes to every lobby member reliably.");
            Add(entries, "network.wgo-state-sync.dispatch", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.WgoStateSyncFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.cs",
                siteToken: "private void HandleWGOStateSyncMessage(",
                fallbackToken: "=> HandleSyncPayload(senderID, ref reader, OnWGOStateSyncReceived);",
                description: "A length-prefixed envelope with bytes left over is dropped before the subscriber.");
            Add(entries, "network.wgo-state-sync.subscribe", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.WgoStateSyncFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/World/WGOStateSync.cs",
                siteToken: "private void OnEnable()",
                fallbackToken: "transport.OnWGOStateSyncReceived += handler;",
                description: "The receiver subscribes to the transport once for each enable cycle and the handler carries the transport and cycle it was subscribed with.");
            Add(entries, "authority.wgo-state-sync.receive", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.WgoStateSyncFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/World/WGOStateSync.cs",
                siteToken: "private void OnWGOStateSyncReceivedFromSubscription(",
                fallbackToken: "!TryCaptureContext(ActorOperationSessionRole.Client, senderID, out var context)",
                description: "A world-object state envelope is taken only by a client, from the subscription it arrived on, with an empty payload refused and the session context captured before any byte is read.");
            Add(entries, "authority.wgo-state-sync.envelope", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.WgoStateSyncFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/World/WGOStateSync.cs",
                siteToken: "private void HandleEnvelope(",
                fallbackToken: "header.SessionEpoch != context.Session.Epoch",
                description: "An envelope of another version, lobby, host or session epoch is dropped; each kind is read with its exact body length and nothing may follow it.");
            Add(entries, "authority.wgo-state-sync.snapshot-origin", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.WgoStateSyncFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/World/WGOStateSync.cs",
                siteToken: "private void HandleSnapshotBytes(",
                fallbackToken: "snapshot.OriginSteamId != context.Session.HostSteamId",
                description: "A snapshot is applied only when its origin and its sender are both the session's host and it is newer than the last one applied.");
            Add(entries, "network.wgo.wire-record.removal-apply", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.ItemField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/World/WGOStateSync.cs",
                siteToken: "private void ApplyRemovedKey(",
                fallbackToken: "if (!IsHostRemovalSource(apply) || removal.Revision == 0U) return;",
                description: "A removal from the host list destroys a unique id only from a host-origin snapshot, only when its revision is newer than the key's stamp in the same session and world, and never a player.");
            Add(entries, "authority.wgo-state-sync.transfer-begin", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.WgoStateSyncFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/World/WGOStateSync.cs",
                siteToken: "private void HandleTransferBegin(",
                fallbackToken: "originSteamId != context.Session.HostSteamId",
                description: "A chunked transfer begins only from the session's host with a shape inside the byte and chunk bounds; later chunks and the end match a transfer that began.");
            Add(entries, "network.dlc-sync.broadcast", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.DlcSyncFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.cs",
                siteToken: "public bool BroadcastDLCSync(byte[] payload, Func<bool> isStillCurrent) =>",
                fallbackToken: "BroadcastSyncPayload(Op.DLCSync, payload, isStillCurrent);",
                description: "The host's DLC snapshot goes to every lobby member reliably, only while its caller proof holds.");
            Add(entries, "network.dlc-sync.broadcast-relay", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.DlcSyncFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.cs",
                siteToken: "public void BroadcastDLCSync(byte[] payload, CSteamID? except = null)",
                fallbackToken: "=> BroadcastSyncPayload(Op.DLCSync, payload, except);",
                description: "The proofless overload of the DLC broadcast, with an optional peer to leave out.");
            Add(entries, "network.dlc-sync.dispatch", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.DlcSyncFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.cs",
                siteToken: "private void HandleDLCSyncMessage(",
                fallbackToken: "=> HandleSyncPayload(senderID, ref reader, OnDLCSyncReceived);",
                description: "A length-prefixed DLC payload with bytes left over is dropped before the subscriber.");
            Add(entries, "authority.dlc-sync.receive", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.DlcSyncFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Multiplayer/Progression/DLCSync.cs",
                siteToken: "private void OnDLCSyncReceived(",
                fallbackToken: "ReportDlcResult(subType, outcome, payload);",
                description: "Only a frame from the current session's bound host is parsed or reported to the baseline coordinator; the payload must carry the current version, and the sub-type picks the refugee or tavern handler when its DLC option is on.");
            Add(entries, "authority.dlc-sync.refugee-receive", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.DlcSyncFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Multiplayer/Progression/DLCSync.RefugeeReceiving.cs",
                siteToken: "private void HandleRefugeeCampSync(",
                fallbackToken: "if (!scope.IsStillBound()) return;",
                description: "A refugee camp snapshot is installed only from the bound host to a client with the option on and the DLC installed, when it is newer than the last one applied.");
            Add(entries, "authority.dlc-sync.tavern-receive", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.DlcSyncFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Multiplayer/Progression/DLCSync.TavernReceiving.cs",
                siteToken: "private void HandleTavernEngineSync(",
                fallbackToken: "if (!scope.IsStillBound()) return;",
                description: "A tavern engine snapshot is installed only from the bound host to a client with the option on and the DLC installed, when it is newer than the last one applied.");
            Add(entries, "authority.dlc-sync.receipt", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.DlcSyncFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Progression/DLCSync.cs",
                siteToken: "private static void ReportDlcResult(",
                fallbackToken: "if (outcome == DlcReceiptOutcome.None || payload == null || payload.Length < 6) return;",
                description: "A payload's outcome reaches the baseline coordinator with its sequence and the digest of its exact bytes, contained so reporting cannot disturb the receive path.");
            Add(entries, "network.worker-sync.broadcast", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.WorkerSyncFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.cs",
                siteToken: "public bool BroadcastWorkerSync(",
                fallbackToken: "payload.Length > WorkerRegistryCodec.MaxPayloadBytes",
                description: "The host's registry goes to every lobby member reliably, only when the record is inside its size bounds.");
            Add(entries, "network.worker-sync.dispatch", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.WorkerSyncFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.cs",
                siteToken: "private void HandleWorkerSyncMessage(",
                fallbackToken: "WorkerSync.Instance?.CanReceiveFrom(senderID) != true",
                description: "A worker frame from anyone but the bound host, with a length outside the record's bounds or bytes left over, is dropped before the payload is allocated.");
            Add(entries, "authority.worker-sync.sender-binding", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.WorkerSyncFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/World/WorkerSync.cs",
                siteToken: "private bool TryGetAuthorizedSender(",
                fallbackToken: "senderID.m_SteamID == binding.HostSteamId",
                description: "A client takes a worker registry only from the exact host its session is bound to while that host is a current lobby member; a host takes none.");
            Add(entries, "authority.worker-sync.receive", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.WorkerSyncFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/World/WorkerSync.cs",
                siteToken: "private void OnWorkerSyncReceived(",
                fallbackToken: "=> ApplyRegistry(senderID, payload, null);",
                description: "The periodic receive path hands the payload to the same apply routine as a targeted baseline offer.");
            Add(entries, "authority.worker-sync.apply", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.WorkerSyncFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Multiplayer/World/WorkerSync.cs",
                siteToken: "private WorkerBaselineApplyResult ApplyRegistry(",
                fallbackToken: "PreservesExistingWorkers(baseline, snapshot)",
                description: "A registry is decoded against the session's lobby, host and epoch, must keep every worker identity this game already holds, and replaces the saved registry only when newer than the last one applied.");
            Add(entries, "authority.worker-sync.broadcast-gate", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.WorkerSyncFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/World/WorkerSync.cs",
                siteToken: "private void LateUpdate()",
                fallbackToken: "!IsSyncEnabled || !IsOnline || !IsHost",
                description: "Only the host captures and publishes its registry, after a worker is created or removed and on a timer, and never while a remote apply is running.");
            Add(entries, "network.story-item.send", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.StoryItemRecordFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.StoryQuestItems.cs",
                siteToken: "internal bool TrySendStoryQuestItemMessage(",
                fallbackToken: "bool toHost = message.Kind == StoryQuestItemMessageKind.Report;",
                description: "A report goes only from a client to the exact lobby owner for its own actor, a record only from the host to a member other than itself, and only inside the session the frame names and within the size bound.");
            Add(entries, "network.story-item.dispatch", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.StoryItemRecordFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.StoryQuestItems.cs",
                siteToken: "private void HandleStoryQuestItem(",
                fallbackToken: "StoryQuestItemLanePolicy.IsAllowed(kind, localIsHost, senderIsHost)",
                description: "The kind byte is checked against the lane's row for the sender and receiver roles before the body is decoded; a body that does not decode exactly, or whose kind differs, is dropped.");
            Add(entries, "authority.story-item.lane-policy", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.StoryItemRecordFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Protocol/StoryQuestItemLanePolicy.cs",
                siteToken: "internal static StoryQuestItemReceive Admit(",
                fallbackToken: "if (senderIsHost || message.ActorSteamId != senderSteamId)",
                description: "The pure receive rule: the kind's direction, the session the frame names, a current lobby member, a report whose actor is its sender and that sender a participant of the world, or a record that comes from the host to a member.");
            Add(entries, "authority.story-item.report-host", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.StoryItemRecordFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Progression/StoryQuestItemRuntime.cs",
                siteToken: "internal static void OnReportReceived(",
                fallbackToken: "if (!admitted) return;",
                description: "An admitted report is queued for the host's judge; a report that cannot stand behind its sender is logged by the judge and records nothing.");
            Add(entries, "authority.story-item.report-queue", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.StoryItemRecordFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Progression/StoryQuestItemHost.cs",
                siteToken: "internal static bool Receive(",
                fallbackToken: "pending.Count >= QueueCapacity",
                description: "The host queues at most 64 events and keeps 16 of them for its own observations: it refuses a report from itself, one that is not valid, one for an item the record does not hold, one past the sender's cap of 16 or the members' share of 48, and one that arrives with the queue full; a host observation that finds the queue full is retried, then logged and counted; a report alone never changes the record.");
            Add(entries, "authority.story-item.set-receive", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.StoryItemRecordFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Multiplayer/Progression/StoryQuestItemRuntime.cs",
                siteToken: "internal static void OnSetReceived(",
                fallbackToken: "set.CampaignId != known",
                description: "A member takes the host's record only for the session it is bound to and the campaign its own session binding or an earlier record names; a record for another campaign, or for any campaign while the member has none, is ignored.");
            Add(entries, "authority.story-item.set-install", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.StoryItemRecordFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Multiplayer/Progression/StoryQuestItemView.cs",
                siteToken: "internal static bool TryInstallNewer(",
                fallbackToken: "record.Revision <= held.Revision",
                description: "A record is installed unless it is not newer than the one held for the same campaign.");
            Add(entries, "authority.story-item.decode", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.StoryItemRecordFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Progression/StoryQuestItemMessage.cs",
                siteToken: "internal static bool TryDecode(byte[] bytes, out StoryQuestItemMessage message)",
                fallbackToken: "stream.Length - stream.Position != frameLength",
                description: "A frame is decoded strictly: a supported version, exact lengths, a valid item id, a canonical record of the frame's own campaign and nothing after it.");
            // ---- campaign records (slice d-save1a): the host's removals, death verdicts and watermark ----
            Add(entries, "persistence.campaign-records.restore-head", StateBoundaryKind.PersistenceRead,
                new[] { StateOwnershipSurface.CampaignRecordFields },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Persistence/CampaignRecordsBinder.cs",
                siteToken: "bool readHead = read is ICampaignProtectiveLoadCutSource cutSource",
                fallbackToken: "if (!readHead || head == null)",
                description: "The exact campaign/session/world head is read through the protective load-cut source when available, with the host head reader as fallback. A failed read or null result restores nothing and is retried; a save with no floor is read as an empty set.");
            Add(entries, "persistence.campaign-records.restore-removals", StateBoundaryKind.PersistenceRead,
                new[] { StateOwnershipSurface.CampaignRecordFields },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Multiplayer/Persistence/CampaignRecordsBinder.cs",
                siteToken: "read.TryRestoreRemovals(removals, truncated, mark)",
                fallbackToken: "the saved removals were refused by the removal ledger",
                description: "The saved removals restore into the bound host world's empty ledger at one next-publication revision, preserving eviction order and the truncation mark. The refusal is logged and retried; prior session binding may have reset per-session state.");
            Add(entries, "persistence.campaign-records.restore-deaths", StateBoundaryKind.PersistenceRead,
                new[] { StateOwnershipSurface.CampaignRecordFields },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Multiplayer/Persistence/CampaignRecordsBinder.cs",
                siteToken: "read.TryRestoreDeaths(keys)",
                fallbackToken: "the saved death verdicts were refused by the death ledger",
                description: "The saved death verdicts are restored into an empty death ledger, so a restored host answers a replayed death as a duplicate. A refusal changes nothing and is logged once.");
            Add(entries, "persistence.campaign-records.restore-watermark", StateBoundaryKind.PersistenceRead,
                new[] { StateOwnershipSurface.CampaignRecordFields },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Multiplayer/Persistence/CampaignRecordsBinder.cs",
                siteToken: "read.TryRestoreWatermark(watermark, partial)",
                fallbackToken: "the saved clock watermark was refused",
                description: "The saved applied-day watermark and its partial days are restored into a fresh clock. A refusal changes nothing and is logged once.");
            Add(entries, "persistence.campaign-records.capture", StateBoundaryKind.PersistenceWrite,
                new[] { StateOwnershipSurface.CampaignRecordFields },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RetainCurrentAndReport, recurses: false,
                file: "Multiplayer/Persistence/CampaignRecordsBinder.cs",
                siteToken: "private static CampaignRecords Gather(ICampaignRecordsHostSource read, Guid campaign)",
                fallbackToken: "if (!read.TryCopyDeaths(deaths)) return null;",
                description: "The next checkpoint's records are gathered from the host's live lists. A list that cannot be read, or a set that fails the canonical checks, yields no live set, so the tip carries the head's records.");
            Add(entries, "persistence.campaign-records.force-snapshot", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.CampaignRecordFields },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.IgnoreAndReport, recurses: false,
                file: "Multiplayer/Persistence/CampaignRecordsBinder.cs",
                siteToken: "read.TryForceFullWorldSnapshot()",
                fallbackToken: "if (!fullSnapshotPending || !read.MembersAdmitted) return;",
                description: "A save with no records floor sends the host's full world-object snapshot once a member is admitted, through the existing forced capture. Nothing is sent before a member is admitted.");
            // ---- end of the S13f lane rows ----
            // ---- S13h lane rows: SleepSync, InteractionZeroHp, PlayerIdentificationColor, and the receive sides of ZoneNavSync and QuestSync ----
            Add(entries, "network.sleep-sync.send-state", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.SleepSyncFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Environment/GameTimeSync.cs",
                siteToken: "private void SubmitLocalSleepState(",
                fallbackToken: "SteamP2PManager.Instance?.SendToHost(writer.ToArray());",
                description: "A client sends only its own sleeping and ready-to-wake flags to the host; the host applies its own flags directly and sends nothing.");
            Add(entries, "network.sleep-sync.broadcast-snapshot", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.SleepSyncFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Environment/GameTimeSync.cs",
                siteToken: "private void BroadcastSleepSnapshot(",
                fallbackToken: "SteamP2PManager.Instance?.BroadcastBinary(writer.ToArray());",
                description: "The host applies its own snapshot first, then sends the sleeping and total counts, the fast-forward flag, the wake cycle and the sleeping roster to every member.");
            Add(entries, "network.sleep-sync.send-wake-complete", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.SleepSyncFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Environment/GameTimeSync.cs",
                siteToken: "private void SendWakeCompletion(",
                fallbackToken: "SteamP2PManager.Instance?.SendToHost(writer.ToArray());",
                description: "A client reports the wake cycle it has finished, to the host only.");
            Add(entries, "network.sleep-sync.broadcast-wake-all", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.SleepSyncFrameField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Environment/GameTimeSync.cs",
                siteToken: "private void HostWakeEveryone(",
                fallbackToken: "writer.Write(SleepMessageWakeAll);",
                description: "The host sends the wake cycle and its own frozen wake clock to every member, only while its clock lease and sleep cycle are still current.");
            Add(entries, "network.sleep-sync.dispatch", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.SleepSyncFrameField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Environment/GameTimeSync.cs",
                siteToken: "public void HandleSleepSyncMessage(",
                fallbackToken: "if (!IsSyncEnabled || !IsOnline || reader.Remaining < 1)",
                description: "The receiver reads the message type first and asks the admission table, before any state changes, whether this role may take this type from this sender and whether the frame holds its fixed fields.");
            Add(entries, "authority.sleep-sync.state-admission", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.SleepSyncFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Environment/SleepSyncAdmissionPolicy.cs",
                siteToken: "internal static bool AdmitsState(",
                fallbackToken: "localIsHost && senderIsRemotePlayer && remaining == StateBytes;",
                description: "Only a host takes a member sleep state, only from a current remote player, and only with exactly its two flag bytes.");
            Add(entries, "authority.sleep-sync.wake-complete-admission", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.SleepSyncFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Environment/SleepSyncAdmissionPolicy.cs",
                siteToken: "internal static bool AdmitsWakeComplete(",
                fallbackToken: "localIsHost && senderIsRemotePlayer && remaining == WakeCompleteBytes;",
                description: "Only a host takes a wake completion, only from a current remote player, and only with exactly its four cycle bytes.");
            Add(entries, "authority.sleep-sync.snapshot-admission", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.SleepSyncFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Environment/SleepSyncAdmissionPolicy.cs",
                siteToken: "internal static bool AdmitsSnapshot(",
                fallbackToken: "!localIsHost && senderIsExpectedHost && remaining >= SnapshotBytes;",
                description: "Only a client takes the party snapshot, only from the lobby owner, and only with its fixed thirteen bytes.");
            Add(entries, "authority.sleep-sync.wake-admission", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.SleepSyncFrameField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Environment/SleepSyncAdmissionPolicy.cs",
                siteToken: "internal static bool AdmitsWakeAll(",
                fallbackToken: "!localIsHost && senderIsAcceptedSessionHost && remaining == WakeAllFrameBytes;",
                description: "Only a client reads a wake-all notice from the host in its accepted session, with exactly its cycle and clock body; the clock lane captures native roots before live Steam ownership queries and judges the sender again before applying the wake.");
            Add(entries, "authority.sleep-sync.wake-clock", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.SleepSyncFrameField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Environment/GameTimeSync.Clock.cs",
                siteToken: "private bool TryHandleClockedWake(",
                fallbackToken: "!transport.TryAcceptWakeTime(sender, message, out wakeLease)",
                description: "A wake is applied only after its exact clock body is read, its sender is the session host and the wake floor accepts it; a refused wake changes no cycle.");
            Add(entries, "authority.sleep-sync.host-state", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.SleepSyncFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Environment/GameTimeSync.cs",
                siteToken: "private bool SetHostSleepState(",
                fallbackToken: "state.Sleeping = true;",
                description: "The host keeps one record for each sender id: a member can set only its own flags, a not-sleeping report removes only that member, and a frame that changes nothing makes the host send nothing.");
            Add(entries, "authority.sleep-sync.roster-tail", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.SleepSyncFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.IgnoreAndReport, recurses: false,
                file: "Multiplayer/Environment/GameTimeSync.cs",
                siteToken: "private HashSet<ulong> TryReadSleepRosterTail(",
                fallbackToken: "count > MaxSleepRosterMembers || count != sleeping ||",
                description: "A roster tail whose version is unknown, whose count disagrees with the sleeping count or the total, or that names an unknown or repeated member is ignored and the last known roster stays.");
            Add(entries, "authority.sleep-sync.snapshot-apply", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.SleepSyncFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Environment/GameTimeSync.cs",
                siteToken: "private void ApplySleepSnapshot(",
                fallbackToken: "if (sleeping < 0 || total <= 0 || sleeping > total)",
                description: "A snapshot is applied only with counts in range; the cycle, the fast-forward permission (only while this player is asleep) and the roster come from the host.");
            Add(entries, "authority.sleep-sync.wake-completion", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.SleepSyncFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Environment/GameTimeSync.cs",
                siteToken: "private void HandleRemoteWakeCompletion(",
                fallbackToken: "!pendingWakeCompletionPeers.Remove(senderID.m_SteamID)",
                description: "A completion counts only for the live barrier and cycle, and only removes its own sender from the waiting set.");
            Add(entries, "network.interaction-zero-hp.relay", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.InteractionZeroHpFrameField },
                new[] { StateOwnershipKind.Campaign, StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/World/HostAuthorityInteractionSync.cs",
                siteToken: "public static bool RelayZeroHpActivity(",
                fallbackToken: "!IsValidatedStockGravedSkull(wgo)",
                description: "A client relays the one terminal operation only for a validated stock object, under its own session epoch and character, with a fresh operation id.");
            Add(entries, "network.interaction-zero-hp.send", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.InteractionZeroHpFrameField },
                new[] { StateOwnershipKind.Campaign, StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.cs",
                siteToken: "public bool SendInteractionZeroHpToHost(",
                fallbackToken: "Op.InteractionZeroHp, (payload?.Length ?? 0) + 8",
                description: "The request goes to the host only, as one length-prefixed reliable payload.");
            Add(entries, "network.interaction-zero-hp.dispatch", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.InteractionZeroHpFrameField },
                new[] { StateOwnershipKind.Campaign, StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.cs",
                siteToken: "private void HandleInteractionZeroHpMessage(",
                fallbackToken: "InlineFrameCodecs.TryReadBoundedSyncPayload(",
                description: "A payload whose length prefix disagrees with the bytes left, or exceeds the terminal codec's 91 bytes, is dropped before the handler.");
            Add(entries, "authority.interaction-zero-hp.receive", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.InteractionZeroHpFrameField },
                new[] { StateOwnershipKind.Campaign, StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/World/HostAuthorityInteractionSync.cs",
                siteToken: "private void OnInteractionZeroHpReceived(",
                fallbackToken: "binding.Epoch != sessionEpoch ||",
                description: "The host decodes the request, binds its epoch and the sender character, checks a replay ledger and a budget, resolves a target on its closed list, checks reach and only then runs the object own zero-hit-point activity; every refusal is logged and nothing is sent back.");
            Add(entries, "authority.interaction-zero-hp.codec", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.InteractionZeroHpFrameField },
                new[] { StateOwnershipKind.Campaign, StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/World/InteractionTerminalCodec.cs",
                siteToken: "public static bool TryDeserialize(",
                fallbackToken: "payload.Length <= FixedBytes ||",
                description: "The request is read only whole: exact version, nonzero ids, an object id of 1 to 64 bytes of strict UTF-8 that accounts for every remaining byte and is on the caller list.");
            Add(entries, "network.player-identification-color.broadcast-assignment", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.PlayerIdentificationColorFrameField },
                new[] { StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Players/PlayerIdentificationColorSync.cs",
                siteToken: "private void BroadcastAssignmentIfChanged(",
                fallbackToken: "if (snapshot.Count == 0)",
                description: "The host sends the complete active assignment to every member only when it changed or a resend is forced, and never an empty one.");
            Add(entries, "network.player-identification-color.send-claim", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.PlayerIdentificationColorFrameField },
                new[] { StateOwnershipKind.Campaign, StateOwnershipKind.Character },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Players/PlayerIdentificationColorSync.cs",
                siteToken: "private void SendLocalClaim(",
                fallbackToken: "if (IsHost)",
                description: "A client reports its own stored hue (or none) to the host only; the host sends no claim.");
            Add(entries, "network.player-identification-color.send-claim-request", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.PlayerIdentificationColorFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Players/PlayerIdentificationColorSync.cs",
                siteToken: "private void SendClaimRequest(",
                fallbackToken: "if (transport == null || peer == CSteamID.Nil)",
                description: "The host asks one named peer to report its claim again.");
            Add(entries, "network.player-identification-color.dispatch", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.PlayerIdentificationColorFrameField },
                new[] { StateOwnershipKind.Campaign, StateOwnershipKind.Character },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Players/PlayerIdentificationColorSync.cs",
                siteToken: "public void HandleMessage(",
                fallbackToken: "remaining > PlayerIdentificationColorCodec.MaxAssignmentBodyBytes",
                description: "A frame that is empty, larger than the biggest assignment or not wholly read is dropped before its kind picks a handler.");
            Add(entries, "authority.player-identification-color.claim", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.PlayerIdentificationColorFrameField },
                new[] { StateOwnershipKind.Campaign, StateOwnershipKind.Character },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Players/PlayerIdentificationColorSync.cs",
                siteToken: "private void HandleClaim(",
                fallbackToken: "if (!IsAdmittedPeer(senderID))",
                description: "Only a host takes a claim, only from an admitted lobby member; it is kept under the sender id, never rerolls an existing campaign record, and is adopted only while the hue is free.");
            Add(entries, "authority.player-identification-color.claim-request", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.PlayerIdentificationColorFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Players/PlayerIdentificationColorSync.cs",
                siteToken: "private void HandleClaimRequest(",
                fallbackToken: "if (!IsExpectedHost(senderID))",
                description: "Only a client takes a claim request, only from the lobby owner.");
            Add(entries, "authority.player-identification-color.assignment", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.PlayerIdentificationColorFrameField },
                new[] { StateOwnershipKind.Campaign, StateOwnershipKind.Character },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Players/PlayerIdentificationColorSync.cs",
                siteToken: "private void HandleAssignment(",
                fallbackToken: "if (!AllEntriesAreLobbyMembers(entries))",
                description: "Only a client takes an assignment, only from the lobby owner, and only if it names current lobby members; the local character stores its own assigned hue from it.");
            Add(entries, "authority.player-identification-color.host-binding", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.PlayerIdentificationColorFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Players/PlayerIdentificationColorSync.cs",
                siteToken: "private bool IsExpectedHost(",
                fallbackToken: "lobby.GetLobbyOwner() != senderID",
                description: "The expected host is the current lobby owner, and it must also be an admitted peer of this lobby.");
            Add(entries, "authority.player-identification-color.decode-claim", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.PlayerIdentificationColorFrameField },
                new[] { StateOwnershipKind.Campaign, StateOwnershipKind.Character },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Players/PlayerIdentificationColorProtocol.cs",
                siteToken: "public static bool TryDecodeClaim(",
                fallbackToken: "body.Length != ClaimBodyBytes ||",
                description: "A claim is exactly three bytes: the kind, a flag that is 0 or 1, and a valid palette index (0 when no hue is claimed).");
            Add(entries, "authority.player-identification-color.decode-assignment", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.PlayerIdentificationColorFrameField },
                new[] { StateOwnershipKind.Campaign, StateOwnershipKind.Character },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Players/PlayerIdentificationColorProtocol.cs",
                siteToken: "public static bool TryDecodeAssignment(",
                fallbackToken: "if (body.Length != 2 + count * 9)",
                description: "An assignment is read only whole: a bounded count, an exact length, ascending nonzero Steam ids, valid palette indexes and no hue used twice.");
            Add(entries, "network.zone-nav-sync.dispatch", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.ZoneNavMessageField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Derived, StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.ZoneNavSnapshots.cs",
                siteToken: "private void HandleZoneNavSyncMessage(",
                fallbackToken: "if (authorizingZoneNavMessage || (receivingZoneNavSnapshot && receivingZoneNavEvent) ||",
                description: "A frame is read only when its declared length fits the envelope bounds and equals the bytes left; the physical sender, scope and roster are checked before the body is read, and again before each subscriber.");
            Add(entries, "authority.zone-nav-sync.receive", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.ZoneNavMessageField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Derived, StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/World/ZoneNavSync.cs",
                siteToken: "private void OnZoneNavSyncReceived(",
                fallbackToken: "(handlingZoneSnapshot || capturingZoneSnapshot || !IsStateReceiverReady || !IsOnline)) return;",
                description: "The subscriber decodes the envelope again and takes a full snapshot only while no snapshot is being captured or handled and the receiver is ready and online. An event passes to HandleZoneEvent, which applies the same guards and reports a host-side drop.");
            Add(entries, "authority.quest-sync.receive", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.QuestSnapshotField },
                new[] { StateOwnershipKind.SessionRuntime, StateOwnershipKind.Derived, StateOwnershipKind.Campaign },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Progression/QuestSync.cs",
                siteToken: "private void OnQuestSyncReceived(",
                fallbackToken: "if (handlingFullSnapshot || capturingFullSnapshot || dispatchingFullSnapshot ||",
                description: "The subscriber decodes the envelope again and takes a full snapshot or one event only while no snapshot or event is being handled, dispatched or captured and the receiver is ready.");
            // ---- end of the S13h lane rows ----
            // ---- S13j lane rows: IntroSkipState, SkipIntro, NpcInteraction and NpcInteractionComplete ----
            Add(entries, "network.intro-skip-state.send-request", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.IntroSkipStateFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.cs",
                siteToken: "public void SendIntroSkipRequest(",
                fallbackToken: "toHost: true,",
                description: "A member's request or cancel to hold the intro skip goes to the host only.");
            Add(entries, "network.intro-skip-state.broadcast-authority", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.IntroSkipStateFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.cs",
                siteToken: "public void BroadcastIntroSkipAuthority(",
                fallbackToken: "if (phase != IntroSkipPhase.Grant && phase != IntroSkipPhase.Release)",
                description: "Only a grant or a release is broadcast as authority; any other phase is dropped before it is written.");
            Add(entries, "network.intro-skip-state.broadcast-progress", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.IntroSkipStateFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.cs",
                siteToken: "public void BroadcastIntroSkipProgress(",
                fallbackToken: "Mathf.Clamp01(progress),",
                description: "The holder broadcasts its hold progress, clamped to 0 to 1, as an unreliable frame.");
            Add(entries, "network.intro-skip-state.send-frame", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.IntroSkipStateFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.cs",
                siteToken: "private void SendIntroSkipState(",
                fallbackToken: "SendToHost(w.ToArray(), sendType);",
                description: "The one writer of the frame: a phase, the owner id, the attempt id and the progress, to the host or to everyone.");
            Add(entries, "network.intro-skip-state.dispatch", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.IntroSkipStateFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.cs",
                siteToken: "private void HandleIntroSkipStateMessage(",
                fallbackToken: "InlineFrameCodecs.TryReadIntroSkipState(ref reader, out byte rawPhase, out ulong ownerSteamId,",
                description: "A frame is read only whole (seventeen bytes) before its values are judged or any subscriber is called.");
            Add(entries, "authority.intro-skip-state.handler-values", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.IntroSkipStateFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.cs",
                siteToken: "private void HandleIntroSkipStateMessage(",
                fallbackToken: "phase > IntroSkipPhase.Release || ownerID == CSteamID.Nil || attemptID == 0 ||",
                description: "A phase past release, a nil owner, a zero attempt or a non-finite progress is dropped with a warning before any subscriber is called.");
            Add(entries, "authority.intro-skip-state.codec", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.IntroSkipStateFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Protocol/InlineFrameCodecs.cs",
                siteToken: "internal static bool TryReadIntroSkipState(",
                fallbackToken: "reader.Remaining != 1 + sizeof(ulong) + sizeof(uint) + sizeof(float)",
                description: "The frame is exactly seventeen bytes: the phase, the owner id, the attempt id and the progress.");
            Add(entries, "authority.intro-skip-state.receive", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.IntroSkipStateFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Patches/Online/Progression/SkipIntroCutscene.cs",
                siteToken: "private void OnIntroSkipStateReceived(",
                fallbackToken: "if (!IsIntroEligible())",
                description: "A frame is acted on only while the intro is showing and the player is in a lobby; then the admission policy decides each phase.");
            Add(entries, "authority.intro-skip-state.request-admission", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.IntroSkipStateFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Progression/IntroSkipStateAdmissionPolicy.cs",
                siteToken: "internal static bool AdmitsRequestOrCancel(",
                fallbackToken: "localIsHost && senderSteamId != 0UL && senderSteamId == ownerSteamId",
                description: "Only the host takes a request or a cancel, and only for the sender's own Steam id.");
            Add(entries, "authority.intro-skip-state.grant-admission", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.IntroSkipStateFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Progression/IntroSkipStateAdmissionPolicy.cs",
                siteToken: "internal static bool AdmitsGrantOrRelease(",
                fallbackToken: "senderIsHost;",
                description: "A grant or a release is taken only from the lobby owner.");
            Add(entries, "authority.intro-skip-state.progress-admission", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.IntroSkipStateFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Progression/IntroSkipStateAdmissionPolicy.cs",
                siteToken: "internal static bool AdmitsProgress(",
                fallbackToken: "attemptId == activeAttemptId;",
                description: "Progress is taken only from the current holder, for the current attempt, with nonzero ids.");
            Add(entries, "authority.intro-skip-state.apply", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.IntroSkipStateFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Patches/Online/Progression/SkipIntroCutscene.cs",
                siteToken: "private void ApplyGrant(",
                fallbackToken: "if (activeSkipperID == ownerID && activeAttemptID == attemptID)",
                description: "A grant names the holder and the attempt of the intro's session state; a repeat of the same grant changes nothing.");
            Add(entries, "network.skip-intro.broadcast", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.SkipIntroFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.cs",
                siteToken: "public void SendSkipIntro()",
                fallbackToken: "[P2P] Sent SkipIntro",
                description: "The host re-broadcasts an accepted skip to everyone; the frame has no body.");
            Add(entries, "network.skip-intro.to-host", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.SkipIntroFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.cs",
                siteToken: "public void SendSkipIntroToHost()",
                fallbackToken: "[P2P] Sent SkipIntro to the host",
                description: "A participant's completed hold is sent to the host alone to be judged; the frame has no body.");
            Add(entries, "network.skip-intro.dispatch", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.SkipIntroFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.cs",
                siteToken: "private void HandleSkipIntroMessage(",
                fallbackToken: "OnSkipIntroReceived?.Invoke(senderID);",
                description: "A skip notice is read only when it has no body.");
            Add(entries, "authority.skip-intro.receive", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.SkipIntroFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Patches/Online/Progression/SkipIntroCutscene.cs",
                siteToken: "private void OnRemoteSkipIntro(",
                fallbackToken: "if (introInstance == null || !needShow || !introInstance.gameObject.activeSelf)",
                description: "A receiver skips its own intro only on the host's re-broadcast, while that intro is still showing.");
            Add(entries, "network.npc-interaction.broadcast", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.NpcInteractionFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.cs",
                siteToken: "public void SendNpcInteraction(",
                fallbackToken: "[P2P] Sent NpcInteraction: tag=",
                description: "A player broadcasts its own NPC interaction, or the host relays an approved one naming the client as owner.");
            Add(entries, "network.npc-interaction.send-to-host", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.NpcInteractionFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.cs",
                siteToken: "public bool SendNpcInteractionToHost(",
                fallbackToken: "[P2P] Sent NpcInteraction request to host",
                description: "A client asks the host for a donkey interaction; spectators receive only the host's approval.");
            Add(entries, "network.npc-interaction.dispatch", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.NpcInteractionFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.cs",
                siteToken: "private void HandleNpcInteractionMessage(",
                fallbackToken: "InlineFrameCodecs.TryReadNpcInteraction(ref reader, out string tag, out string objId,",
                description: "A frame is read only whole before the subscriber is called; a missing owner means the sender.");
            Add(entries, "authority.npc-interaction.codec", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.NpcInteractionFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Protocol/InlineFrameCodecs.cs",
                siteToken: "internal static bool TryReadNpcInteraction(",
                fallbackToken: "reader.Remaining < Vector3Bytes || !TryReadFiniteVector3(ref reader, out Vector3 readPosition))",
                description: "Two strings, a finite position, then an optional zone and an optional owner id that must be exactly eight bytes.");
            Add(entries, "authority.npc-interaction.owner-admission", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.NpcInteractionFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/World/NpcInteractionAdmissionPolicy.cs",
                siteToken: "internal static bool Admits(",
                fallbackToken: "(interactionOwnerSteamId == senderSteamId || senderIsCurrentHost);",
                description: "The claimed owner must be the sender, or the sender must be the current host; both ids are nonzero.");
            Add(entries, "authority.npc-interaction.receive", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.NpcInteractionFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Patches/Online/World/NpcInteractionSyncPatches.cs",
                siteToken: "private static void OnRemoteNpcInteraction(",
                fallbackToken: "if (!onlineCoop.IsRemotePlayer(senderID)) return;",
                description: "A sender that is not a remote player is dropped; then the owner rule runs before any state changes.");
            Add(entries, "authority.npc-interaction.host-donkey-approval", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.NpcInteractionFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Patches/Online/World/NpcInteractionSyncPatches.cs",
                siteToken: "private static void OnRemoteNpcInteraction(",
                fallbackToken: "if (isDonkey && onlineCoop.IsHost)",
                description: "The host takes a client's donkey request only with no other interaction on the presentation lane and a current character admission, resolves the donkey itself and relays the approval.");
            Add(entries, "authority.npc-interaction.client-donkey-approval", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.NpcInteractionFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Patches/Online/World/NpcInteractionSyncPatches.cs",
                siteToken: "private static void OnRemoteNpcInteraction(",
                fallbackToken: "senderID == clientDonkeyRequestHost &&",
                description: "A client takes a donkey approval only from the lobby owner it asked and only for its own character.");
            Add(entries, "network.npc-interaction-complete.broadcast", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.NpcInteractionCompleteFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.cs",
                siteToken: "public void SendNpcInteractionComplete(",
                fallbackToken: "[P2P] Sent NpcInteractionComplete: tag=",
                description: "A player tells everyone that its NPC interaction ended, by tag and object id.");
            Add(entries, "network.npc-interaction-complete.dispatch", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.NpcInteractionCompleteFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.cs",
                siteToken: "private void HandleNpcInteractionCompleteMessage(",
                fallbackToken: "InlineFrameCodecs.TryReadNpcInteractionComplete(ref reader, out string tag, out string objId))",
                description: "A frame is read only whole before the subscriber is called.");
            Add(entries, "authority.npc-interaction-complete.codec", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.NpcInteractionCompleteFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Protocol/InlineFrameCodecs.cs",
                siteToken: "internal static bool TryReadNpcInteractionComplete(",
                fallbackToken: "reader.Remaining != 0) return false;",
                description: "Two strings and nothing after them.");
            Add(entries, "authority.npc-interaction-complete.receive", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.NpcInteractionCompleteFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Patches/Online/World/NpcInteractionSyncPatches.cs",
                siteToken: "private static void OnRemoteNpcInteractionComplete(",
                fallbackToken: "observedNpcInteractionSender != senderID",
                description: "A completion ends only the observation held for that sender and only when the tag and object id match it.");
            // ---- end of the S13j lane rows ----
            // ---- Dialogue lane rows (WP-5 S4: opcodes 30 to 36) ----
            Add(entries, "network.dialogue.start-send", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.DialogueFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.cs",
                siteToken: "public void SendDialogueStart(",
                fallbackToken: "w.Write(npcId ?? \"\");",
                description: "A player tells everyone which NPC or scene its own dialogue is with. Nothing calls this typed writer today: the Start frame is written by the legacy multi-opcode writer.");
            Add(entries, "network.dialogue.advance-send", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.DialogueFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.cs",
                siteToken: "public void SendDialogueAdvance(",
                fallbackToken: "MsgWriter(Op.DialogueAdvance))",
                description: "A player tells everyone it advanced its own dialogue; the frame has no body. Nothing calls this typed writer today: the Advance frame is written by the legacy multi-opcode writer.");
            Add(entries, "network.dialogue.end-send", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.DialogueFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.cs",
                siteToken: "public void SendDialogueEnd(",
                fallbackToken: "MsgWriter(Op.DialogueEnd))",
                description: "A player tells everyone its own dialogue ended; the frame has no body. Nothing calls this typed writer today: the End frame is written by the legacy multi-opcode writer.");
            Add(entries, "network.dialogue.choice-send", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.DialogueFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.cs",
                siteToken: "public void SendDialogueChoice(",
                fallbackToken: "[P2P] Refused DialogueChoice without a valid menu",
                description: "A player tells everyone which answer it picked on its own menu, naming the menu owner and generation; a choice without a valid menu generation is refused and logged.");
            Add(entries, "network.dialogue.options-send", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.DialogueFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.cs",
                siteToken: "public void SendDialogueOptions(",
                fallbackToken: "[P2P] Refused DialogueOptions without a valid menu",
                description: "A player publishes the visible answers of its own menu under a new menu generation, at most 64 answers and 32 children each; a list without a valid menu generation is refused and logged.");
            Add(entries, "network.dialogue.hover-send", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.DialogueFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.cs",
                siteToken: "public void SendDialogueHover(",
                fallbackToken: "MsgWriter(Op.DialogueHover))",
                description: "A player tells everyone which answer of its own menu is highlighted; the frame is one index with no menu owner or generation.");
            Add(entries, "network.dialogue.bubble-send", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.DialogueFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.cs",
                siteToken: "public void SendDialogueBubble(",
                fallbackToken: "w.Write(speakerId ?? \"\");",
                description: "A speaker key and a line of text for each receiver to make the resolved speaker say; the frame names no session, owner or sequence.");
            Add(entries, "network.dialogue.legacy-send", StateBoundaryKind.NetworkEgress,
                new[] { StateOwnershipSurface.DialogueFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.cs",
                siteToken: "public bool SendDialogueMessage(",
                fallbackToken: "[P2P] Unknown dialogue message format",
                description: "The legacy multi-opcode writer, to one lobby member at a time, which is what the Start, Advance and End notifiers actually use; its Choice and Bubble branches have no producer; a message of an unknown shape is refused and logged.");
            Add(entries, "network.dialogue.dispatch", StateBoundaryKind.NetworkIngress,
                new[] { StateOwnershipSurface.DialogueFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Network/Steam/SteamP2PManager.cs",
                siteToken: "case Op.DialogueStart:",
                fallbackToken: "OnDialogueMessage?.Invoke(senderID, reader.Op, reader);",
                description: "Seven opcodes share one dispatch case and reach one subscriber with the authenticated sender; the transport reads none of them.");
            Add(entries, "authority.dialogue.receive", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.DialogueFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Progression/DialogueSync.cs",
                siteToken: "private void OnDialogueMessageReceived(",
                fallbackToken: "if (TryReadDialogueStart(ref reader, out string npcId))",
                description: "The subscriber reads each frame whole with that frame's own reader and calls the frame's handler only when the read succeeded.");
            Add(entries, "authority.dialogue.read-choice", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.DialogueFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Progression/DialogueSync.cs",
                siteToken: "private bool TryReadDialogueChoice(",
                fallbackToken: "reader.Remaining < 25 ||",
                description: "A choice needs the codec marker, a nonzero menu owner, a nonzero menu generation within the maximum, a non-negative index and a non-empty answer id, and nothing after them.");
            Add(entries, "authority.dialogue.read-options", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.DialogueFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Progression/DialogueSync.cs",
                siteToken: "private bool TryReadDialogueOptions(",
                fallbackToken: "optionCount <= 0 || optionCount > 64",
                description: "An option list needs the codec marker, a nonzero menu generation within the maximum, one to 64 answers and nothing after them.");
            Add(entries, "authority.dialogue.read-answer", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.DialogueFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Progression/DialogueSync.cs",
                siteToken: "private static AnswerVisualData ReadAnswerVisualData(",
                fallbackToken: "if (childCount > 32)",
                description: "An answer has at most 32 children, nested one level deep; a deeper or wider answer throws and the whole list is refused.");
            Add(entries, "authority.dialogue.start-receive", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.DialogueFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Progression/DialogueSync.cs",
                siteToken: "private void HandleRemoteDialogueStart(",
                fallbackToken: "BindRemoteDialogueActor(actor, npcId, replaceCurrent: true);",
                description: "A start is taken only for an admitted remote player's own actor and replaces only that player's own retained dialogue record.");
            Add(entries, "authority.dialogue.advance-receive", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.DialogueFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Progression/DialogueSync.cs",
                siteToken: "private void HandleRemoteDialogueAdvance(",
                fallbackToken: "RetainedDialogueRecord record = BindRemoteDialogueActor(actor);",
                description: "An advance is taken only for an admitted remote player's own actor and is queued on that player's own retained record; the frame has no dialogue lifetime.");
            Add(entries, "authority.dialogue.choice-receive", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.DialogueFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Progression/DialogueSync.cs",
                siteToken: "private void HandleRemoteDialogueChoice(",
                fallbackToken: "dialogue choice without exact menu/session ownership",
                description: "A choice is claimed first against the sender's own menu grant, then applied, replayed from a buffer or held as a candidate; with no exact owner and session it is refused.");
            Add(entries, "authority.dialogue.choice-claim", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.DialogueFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Progression/DialogueSync.cs",
                siteToken: "private RemoteMenuGrant TryClaimRemoteMenuChoice(",
                fallbackToken: "grant.ChoiceConsumed ||",
                description: "A menu grant is claimed once, only by its own owner, for its current generation and for an index whose answer id is the sent text.");
            Add(entries, "authority.dialogue.options-receive", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.DialogueFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Progression/DialogueSync.cs",
                siteToken: "private void HandleRemoteDialogueOptions(",
                fallbackToken: "!IsSameActorBinding(retainedActor, actor) ||",
                description: "An option list is installed only on the sender's own retained record under the sender's exact actor binding.");
            Add(entries, "authority.dialogue.options-grant", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.DialogueFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Progression/DialogueSync.cs",
                siteToken: "private bool TryInstallRemoteMenuGrant(",
                fallbackToken: "stale or replayed dialogue options generation",
                description: "A menu grant is installed only for the menu owner's own actor, above that owner's high-water generation and within the owner capacity.");
            Add(entries, "authority.dialogue.hover-receive", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.DialogueFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Progression/DialogueSync.cs",
                siteToken: "private void HandleRemoteDialogueHover(",
                fallbackToken: "selectedGrant.OwnerSender != senderID ||",
                description: "A highlight is shown only on the read-only copy of the sender's own menu; the frame carries no generation.");
            Add(entries, "authority.dialogue.end-receive", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.DialogueFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Progression/DialogueSync.cs",
                siteToken: "private void HandleRemoteDialogueEnd(",
                fallbackToken: "dialogue end without an exact retained owner lifetime",
                description: "An end releases only the sender's own current retained record; the frame has no dialogue lifetime.");
            Add(entries, "authority.dialogue.bubble-receive", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.DialogueFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Progression/DialogueSync.cs",
                siteToken: "private void HandleRemoteSpeechBubble(",
                fallbackToken: "if (WasRecentlySeen(fingerprint)) return;",
                description: "A line is spoken by a speaker this machine resolves, only for an admitted remote player and not when the same line was seen a moment ago.");
            Add(entries, "authority.dialogue.advance-notify", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.DialogueFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Progression/DialogueSync.cs",
                siteToken: "public void NotifyDialogueAdvance(",
                fallbackToken: "if (!IsLocallyOwnedDialogue || !ShouldSyncDialogue())",
                description: "A player sends an advance only while it owns the dialogue and dialogue sync applies.");
            Add(entries, "authority.dialogue.choice-notify", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.DialogueFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Progression/DialogueSync.cs",
                siteToken: "public void NotifyDialogueChoice(",
                fallbackToken: "menuOwnerSteamId != localSteamId ||",
                description: "A player sends a choice only on a menu it owns, with a live menu generation, while it owns the dialogue.");
            Add(entries, "authority.dialogue.hover-notify", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.DialogueFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Progression/DialogueSync.cs",
                siteToken: "public void NotifyDialogueHover(",
                fallbackToken: "!IsLocallyOwnedDialogue)",
                description: "A player sends a highlight only while it owns the dialogue.");
            Add(entries, "authority.dialogue.end-notify", StateBoundaryKind.AuthorityAdmission,
                new[] { StateOwnershipSurface.DialogueFrameField },
                new[] { StateOwnershipKind.SessionRuntime },
                StateBoundaryFallback.RejectAndReport, recurses: false,
                file: "Multiplayer/Progression/DialogueSync.cs",
                siteToken: "public void NotifyDialogueEnd(",
                fallbackToken: "if (!IsLocallyOwnedDialogue) return;",
                description: "A player announces the end only of a dialogue it owns.");
            // ---- end of the Dialogue lane rows ----

            var array = entries.ToArray();
            Array.Sort(
                array,
                (left, right) => string.CompareOrdinal(left.Id, right.Id));
            return array;
        }

        private static void AddMutationPrimitive(
            List<StateBoundaryEntry> entries,
            string id,
            string siteToken,
            string fallbackToken,
            string description)
        {
            Add(
                entries,
                id,
                StateBoundaryKind.GenericMutationPrimitive,
                new[] { StateOwnershipSurface.PlayerGameResParameter },
                new[]
                {
                    StateOwnershipKind.Campaign,
                    StateOwnershipKind.Character,
                    StateOwnershipKind.SessionRuntime,
                    StateOwnershipKind.LocalConfiguration,
                    StateOwnershipKind.ContextualSplit
                },
                StateBoundaryFallback.IgnoreAndReport,
                recurses: true,
                file: "Patches/Online/Players/PlayerParamSyncPatches.cs",
                siteToken: siteToken,
                fallbackToken: fallbackToken,
                description: description);
        }

        private static void Add(
            List<StateBoundaryEntry> entries,
            string id,
            StateBoundaryKind kind,
            StateOwnershipSurface[] surfaces,
            StateOwnershipKind[] ownershipKinds,
            StateBoundaryFallback fallback,
            bool recurses,
            string file,
            string siteToken,
            string fallbackToken,
            string description)
        {
            entries.Add(
                new StateBoundaryEntry(
                    id,
                    kind,
                    surfaces,
                    ownershipKinds,
                    fallback,
                    recurses,
                    file,
                    siteToken,
                    fallbackToken,
                    description));
        }
    }
}
