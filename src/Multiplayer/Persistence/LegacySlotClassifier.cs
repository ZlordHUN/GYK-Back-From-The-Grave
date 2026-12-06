using System;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    internal enum LegacySlotOutcome : byte
    {
        /// <summary>Not a legacy co-op host save: nothing to convert and nothing to report.</summary>
        NotLegacy = 0,

        /// <summary>A legacy host save whose position sidecar names the local player as its host.</summary>
        ConvertibleHostBound = 1,

        /// <summary>
        /// A legacy save nothing binds to a host. It converts only after the
        /// local player confirms once that it is their own save.
        /// </summary>
        ConvertibleNeedsConfirmation = 2,

        /// <summary>Ambiguous or unsafe: nothing is converted, guessed or written.</summary>
        Quarantine = 3
    }

    /// <summary>How the host of a convertible save was established.</summary>
    internal enum LegacyHostBinding : byte
    {
        None = 0,

        /// <summary>The save's position sidecar flags the local player as its one host.</summary>
        Sidecar = 1,

        /// <summary>No sidecar bound the host; the local player confirmed the save is theirs.</summary>
        UserConfirmed = 2
    }


    /// <summary>
    /// Why a verdict is what it is. The values group by outcome and are not
    /// persisted anywhere, so a later slice may add members; nothing may store
    /// or compare the numbers.
    /// </summary>
    internal enum LegacySlotReason : byte
    {
        None = 0,

        // Not legacy.
        /// <summary>A typed campaign slot (<c>coop_</c> and 32 hex digits).</summary>
        TypedCampaignSlot = 1,

        /// <summary>No <c>.info</c>: the game does not list this as a save slot.</summary>
        NoSlot = 2,

        /// <summary>A save with no sign of co-op use at all.</summary>
        VanillaSlot = 3,

        // Convertible.
        SidecarBindsHost = 10,
        HostNeedsConfirmation = 11,

        // Quarantine.
        UnsupportedSlotName = 20,
        LocalSteamIdUnknown = 21,
        DownloadedCopyListedInCache = 22,
        DownloadedCopyByName = 23,
        DownloadedCopyByContent = 24,
        CacheUnreliable = 25,
        InfoUnreadable = 30,
        InfoMalformed = 31,
        DataMissing = 32,
        DataUnreadable = 33,
        DataTooLarge = 34,
        DataSeedUnreadable = 35,
        SidecarUnreadable = 40,
        SidecarMalformed = 41,
        SidecarSlotMismatch = 42,
        SidecarHostAmbiguous = 43,
        SidecarHostIsAnotherPlayer = 44,
        IdentityUnreadable = 50,
        IdentityMalformed = 51,
        IdentitySeedMismatch = 52,
        IdentityExcludesLocalHost = 53,
        RosterTooLarge = 60
    }

    /// <summary>
    /// The immutable verdict on one slot. A convertible verdict carries exactly
    /// what a conversion claim records: the host, how it was established, the
    /// world seed, the digests of the bytes that were judged and the players
    /// the slot's own files name. Any other verdict carries only its reason.
    /// </summary>
    internal sealed class LegacySlotClassification
    {
        private readonly byte[] datSha256;
        private readonly byte[] infoSha256;
        private readonly LegacyRoster roster;

        private LegacySlotClassification(string basename, LegacySlotOutcome outcome,
            LegacySlotReason reason, LegacyHostBinding binding, ulong hostSteamId,
            int worldSeed, byte[] datDigest, byte[] infoDigest, LegacyRoster legacyRoster)
        {
            Basename = basename;
            Outcome = outcome;
            Reason = reason;
            HostBinding = binding;
            HostSteamId = hostSteamId;
            WorldSeed = worldSeed;
            datSha256 = datDigest;
            infoSha256 = infoDigest;
            roster = legacyRoster ?? LegacyRoster.Empty;
        }

        internal string Basename { get; }
        internal LegacySlotOutcome Outcome { get; }
        internal LegacySlotReason Reason { get; }

        /// <summary>
        /// Sidecar when the save's sidecar binds the host; otherwise None. A
        /// save that needs confirmation is not bound until a claim records the
        /// confirmation (<see cref="LegacyHostBinding.UserConfirmed"/>).
        /// </summary>
        internal LegacyHostBinding HostBinding { get; }

        /// <summary>The host of a convertible save: always the local player. Zero otherwise.</summary>
        internal ulong HostSteamId { get; }

        /// <summary>The <c>dungeon_seed</c> of a convertible save; -1 otherwise.</summary>
        internal int WorldSeed { get; }

        /// <summary>The players this slot's sidecar and identity record name, plus the host.</summary>
        internal LegacyRoster Roster => roster;

        internal bool IsConvertible =>
            Outcome == LegacySlotOutcome.ConvertibleHostBound ||
            Outcome == LegacySlotOutcome.ConvertibleNeedsConfirmation;

        internal byte[] GetDatSha256() => datSha256 == null ? null : (byte[])datSha256.Clone();
        internal byte[] GetInfoSha256() => infoSha256 == null ? null : (byte[])infoSha256.Clone();

        /// <summary>
        /// The idempotence key of a convertible save: its basename and the
        /// digests of the exact <c>.dat</c> and <c>.info</c> bytes judged. Null
        /// for any other verdict.
        /// </summary>
        internal byte[] ComputeClaimKey() =>
            IsConvertible && LegacyConversionClaimKey.TryCompute(Basename, datSha256,
                infoSha256, out byte[] key) ? key : null;

        internal static LegacySlotClassification NotLegacy(string basename, LegacySlotReason reason) =>
            new LegacySlotClassification(basename, LegacySlotOutcome.NotLegacy, reason,
                LegacyHostBinding.None, 0UL, -1, null, null, null);

        internal static LegacySlotClassification Quarantine(string basename, LegacySlotReason reason) =>
            new LegacySlotClassification(basename, LegacySlotOutcome.Quarantine, reason,
                LegacyHostBinding.None, 0UL, -1, null, null, null);

        internal static LegacySlotClassification Convertible(string basename,
            LegacySlotOutcome outcome, ulong host, int worldSeed, byte[] datDigest,
            byte[] infoDigest, LegacyRoster everyone)
        {
            bool bound = outcome == LegacySlotOutcome.ConvertibleHostBound;
            return new LegacySlotClassification(basename, outcome,
                bound ? LegacySlotReason.SidecarBindsHost : LegacySlotReason.HostNeedsConfirmation,
                bound ? LegacyHostBinding.Sidecar : LegacyHostBinding.None,
                host, worldSeed, (byte[])datDigest.Clone(), (byte[])infoDigest.Clone(), everyone);
        }
    }

    /// <summary>
    /// Decides what a pre-typed co-op save is, from the save's own files, the
    /// local Steam ID and the downloaded-save cache. The decision is a pure
    /// function of the evidence: it reads nothing but the files named after
    /// the slot (and the cache), writes nothing, and guesses nothing. A save is
    /// convertible only when its host is the local player and every file that
    /// speaks about the campaign agrees; the first thing that does not agree
    /// quarantines it.
    /// <para>
    /// Rules, in order. A name that cannot be looked up safely is quarantined
    /// unread. A typed campaign name is not legacy. A slot without an
    /// <c>.info</c> is not a slot. A slot with no sign of co-op use is an
    /// ordinary save. Anything else is a co-op candidate and is quarantined if
    /// its name cannot be a claim, if the local player is unknown, if it is a
    /// downloaded copy (listed in the cache, named like one, or holding cached
    /// content), if its <c>.info</c> or <c>.dat</c> cannot be used, if its
    /// position sidecar is malformed, names another slot, flags no single
    /// host, or flags a host other than the local player, if its identification
    /// record is malformed, belongs to another world seed, or does not list the
    /// local player, or if the players named exceed what a campaign can hold.
    /// What remains converts: bound to the local player when the sidecar says
    /// so, and otherwise only after the player confirms, and then only while
    /// the downloaded-save cache can be trusted to say the save is not a copy.
    /// </para>
    /// </summary>
    internal static class LegacySlotClassifier
    {
        /// <summary>Reads the slot's evidence (reads only) and classifies it.</summary>
        internal static LegacySlotClassification Classify(ILegacySlotFileReader files,
            ILegacyDatSeedReader seeds, string basename, ulong localSteamId) =>
            Classify(LegacySlotEvidence.Read(files, seeds, basename, localSteamId));

        internal static LegacySlotClassification Classify(LegacySlotEvidence evidence)
        {
            if (evidence == null) throw new ArgumentNullException(nameof(evidence));
            string name = evidence.Basename;
            if (!evidence.NameLookupSafe)
                return LegacySlotClassification.Quarantine(name, LegacySlotReason.UnsupportedSlotName);
            if (LegacySlotNames.IsTypedCampaignName(name))
                return LegacySlotClassification.NotLegacy(name, LegacySlotReason.TypedCampaignSlot);
            if (evidence.InfoState == LegacyFileState.Absent)
                return LegacySlotClassification.NotLegacy(name, LegacySlotReason.NoSlot);
            if (!evidence.IsCoopCandidate)
                return LegacySlotClassification.NotLegacy(name, LegacySlotReason.VanillaSlot);

            // From here the slot shows co-op use, so it either converts or is
            // reported: every refusal below is a quarantine, never a silent skip.
            if (!LegacySlotNames.IsClaimSafe(name))
                return LegacySlotClassification.Quarantine(name, LegacySlotReason.UnsupportedSlotName);
            if (evidence.LocalSteamId == 0UL)
                return LegacySlotClassification.Quarantine(name, LegacySlotReason.LocalSteamIdUnknown);

            if (evidence.CacheIsReliable && evidence.Cache.ListsLocalSlot(name))
                return LegacySlotClassification.Quarantine(name, LegacySlotReason.DownloadedCopyListedInCache);
            if (LegacySlotNames.IsDownloadedCopyName(name))
                return LegacySlotClassification.Quarantine(name, LegacySlotReason.DownloadedCopyByName);
            if (evidence.CacheIsReliable && evidence.DatState == LegacyFileState.Present &&
                evidence.Cache.ListsContentHash(evidence.DatSha256))
                return LegacySlotClassification.Quarantine(name, LegacySlotReason.DownloadedCopyByContent);

            if (evidence.InfoState != LegacyFileState.Present)
                return LegacySlotClassification.Quarantine(name, LegacySlotReason.InfoUnreadable);
            if (!LegacyInfoShape.IsNativeInfoFormat1(evidence.InfoBytes))
                return LegacySlotClassification.Quarantine(name, LegacySlotReason.InfoMalformed);
            switch (evidence.DatState)
            {
                case LegacyFileState.Present: break;
                case LegacyFileState.Absent:
                    return LegacySlotClassification.Quarantine(name, LegacySlotReason.DataMissing);
                case LegacyFileState.TooLarge:
                    return LegacySlotClassification.Quarantine(name, LegacySlotReason.DataTooLarge);
                default:
                    return LegacySlotClassification.Quarantine(name, LegacySlotReason.DataUnreadable);
            }
            if (!evidence.DatWorldSeedKnown)
                return LegacySlotClassification.Quarantine(name, LegacySlotReason.DataSeedUnreadable);

            ulong local = evidence.LocalSteamId;
            LegacySidecarFacts sidecar = null;
            switch (evidence.SidecarState)
            {
                case LegacyFileState.Absent:
                    break;
                case LegacyFileState.Present:
                    sidecar = LegacySidecarProbe.Probe(evidence.SidecarBytes, name);
                    switch (sidecar.Kind)
                    {
                        case LegacySidecarKind.Malformed:
                            return LegacySlotClassification.Quarantine(name, LegacySlotReason.SidecarMalformed);
                        case LegacySidecarKind.SlotMismatch:
                            return LegacySlotClassification.Quarantine(name, LegacySlotReason.SidecarSlotMismatch);
                        case LegacySidecarKind.HostAmbiguous:
                            return LegacySlotClassification.Quarantine(name, LegacySlotReason.SidecarHostAmbiguous);
                        case LegacySidecarKind.Players:
                            if (sidecar.FlaggedHost != local)
                                return LegacySlotClassification.Quarantine(name,
                                    LegacySlotReason.SidecarHostIsAnotherPlayer);
                            break;
                    }
                    break;
                case LegacyFileState.TooLarge:
                    return LegacySlotClassification.Quarantine(name, LegacySlotReason.SidecarMalformed);
                default:
                    return LegacySlotClassification.Quarantine(name, LegacySlotReason.SidecarUnreadable);
            }

            LegacyIdentityFacts identity = null;
            switch (evidence.IdentityState)
            {
                case LegacyFileState.Absent:
                    break;
                case LegacyFileState.Present:
                    if (!LegacyIdentityProbe.TryProbe(evidence.IdentityBytes, out identity))
                        return LegacySlotClassification.Quarantine(name, LegacySlotReason.IdentityMalformed);
                    if (identity.WorldSeed != evidence.DatWorldSeed)
                        return LegacySlotClassification.Quarantine(name, LegacySlotReason.IdentitySeedMismatch);
                    if (identity.Members.Count > 0 && !identity.Members.Contains(local))
                        return LegacySlotClassification.Quarantine(name,
                            LegacySlotReason.IdentityExcludesLocalHost);
                    break;
                case LegacyFileState.TooLarge:
                    return LegacySlotClassification.Quarantine(name, LegacySlotReason.IdentityMalformed);
                default:
                    return LegacySlotClassification.Quarantine(name, LegacySlotReason.IdentityUnreadable);
            }

            LegacyRoster roster = LegacyRoster.Empty
                .Union(sidecar != null ? sidecar.Members : null, local)
                .Union(identity != null ? identity.Members : null, local);
            if (roster.Count > LegacyConversionClaimCodec.MaximumRosterCount)
                return LegacySlotClassification.Quarantine(name, LegacySlotReason.RosterTooLarge);

            bool bound = sidecar != null && sidecar.Kind == LegacySidecarKind.Players;
            if (!bound && evidence.CacheIsUnreliable)
                return LegacySlotClassification.Quarantine(name, LegacySlotReason.CacheUnreliable);
            return LegacySlotClassification.Convertible(name,
                bound ? LegacySlotOutcome.ConvertibleHostBound
                      : LegacySlotOutcome.ConvertibleNeedsConfirmation,
                local, evidence.DatWorldSeed, evidence.DatSha256, evidence.InfoSha256, roster);
        }
    }
}
