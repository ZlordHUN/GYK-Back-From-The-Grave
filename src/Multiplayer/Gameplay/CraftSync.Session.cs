using System;
using System.IO;
using System.Text;
using GraveyardKeeperCoop.Multiplayer.Operations;
using Steamworks;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class CraftSync
    {
        private static CraftSequenceState retainedCraftSequences;
        private CraftSequenceState craftSequenceMirror;

        // The context a station lease read works in (CraftSync.TryReadLeaseStationFacts): the session, sequences and host
        // that TryCaptureCraftSessionContext gives a request, with nothing reset. A session the lane has not adopted yet,
        // or a sequence table that does not match it, is refused here, because adopting it would write.
        private bool TryCaptureLeaseReadContext(CSteamID sender, out CraftSnapshotContext context)
        {
            context = CaptureCraftContext(sender);
            if (!context.IsCurrent() || !context.Transport.TryGetBoundCraftSnapshotSession(out var session) ||
                session == null || session.LobbyId != context.LobbyId.m_SteamID ||
                (session.Role == ActorOperationSessionRole.Host) != context.Host) return false;
            if (context.WorldGenerationId == 0UL && retainedCraftSequences != null &&
                retainedCraftSequences.MatchesSession(session))
                context.WorldGenerationId = retainedCraftSequences.WorldGenerationId;
            if (!context.IsCurrent() || retainedCraftSequences == null ||
                !retainedCraftSequences.Matches(session, context.WorldGenerationId)) return false;
            context.Session = session;
            context.Sequences = retainedCraftSequences;
            context.HostId = new CSteamID(session.HostSteamId);
            return context.IsCurrent();
        }

        // Binding and sequence adoption are passive. Capture must not query
        // Steam (or initialize native definitions) before freezing native state.
        private bool TryCaptureCraftSessionContext(CSteamID sender, out CraftSnapshotContext context, bool authenticate = true)
        {
            context = CaptureCraftContext(sender);
            if (!context.IsCurrent() || !context.Transport.TryGetBoundCraftSnapshotSession(out var session) ||
                session == null || !context.IsCurrent() || session.LobbyId != context.LobbyId.m_SteamID ||
                (session.Role == ActorOperationSessionRole.Host) != context.Host) return false;
            if (context.WorldGenerationId == 0UL && retainedCraftSequences != null &&
                retainedCraftSequences.MatchesSession(session))
                context.WorldGenerationId = retainedCraftSequences.WorldGenerationId;
            // A missing active-world provider can mean a native-root transition
            // is still in flight. Retain established nonzero custody while it
            // is unavailable, and refuse this context until that exact world or
            // a successor generation is available again.
            if (!context.IsCurrent()) return false;
            if (retainedCraftSequences == null ||
                !retainedCraftSequences.Matches(session, context.WorldGenerationId))
            {
                // Do not carry leases, pending resumes or completed operations
                // into another campaign, even if Unity keeps this component.
                if (craftSequenceMirror != null)
                {
                    ResetCraftSessionOperations();
                    ResetCraftSnapshotSending();
                    LastSentFingerprint = string.Empty;
                    ForceNextSend = true;
                }
                retainedCraftSequences = new CraftSequenceState(session,
                    context.WorldGenerationId);
            }
            context.Session = session;
            context.Sequences = retainedCraftSequences;
            context.HostId = new CSteamID(session.HostSteamId);
            // The base fields are diagnostics/scheduler mirrors, never authority.
            if (!ReferenceEquals(craftSequenceMirror, retainedCraftSequences))
            {
                craftSequenceMirror = retainedCraftSequences;
                stationLeaseRevisions = retainedCraftSequences.AuthorityIds.StationLeaseRevisions;
                ClearSequences();
            }
            foreach (var pair in retainedCraftSequences.Received)
                RecordAcceptedSequence(pair.Value, new CSteamID(pair.Key));
            NextSequence = retainedCraftSequences.NextSequence;
            return context.IsCurrent() && (!authenticate || context.Authorize(outgoing: sender == CSteamID.Nil));
        }

        private void RecordCraftSequence(CraftSnapshotContext context, uint sequence)
        {
            context.Sequences.RecordAccepted(context.Sender.m_SteamID, sequence);
            RecordAcceptedSequence(sequence, context.Sender);
        }

        private bool SendCraftEvent(CraftSnapshotContext context, byte subtype, Action<BinaryWriter> writeFields,
            Func<bool> passiveProof = null)
        {
            if (!CraftMessageCodec.EnsureWireFieldCoverage(subtype)) return false;
            if (context == null || writeFields == null || !context.Authorize(passiveProof, outgoing: true) ||
                !CraftMessageCodec.EnsureWireFieldCoverage(subtype) ||
                context.Sequences.NextSequence == uint.MaxValue) return false;
            try
            {
                uint sequence = context.Sequences.NextSequence;
                byte[] body;
                using (var stream = new MemoryStream())
                using (var writer = new BinaryWriter(stream, new UTF8Encoding(false, true)))
                {
                    writer.Write(PayloadVersion); writer.Write(subtype); writer.Write(sequence);
                    writeFields(writer);
                    if (!CraftMessageCodec.EnsureWireFieldCoverage(subtype) || !context.IsCurrent()) return false;
                    writer.Flush(); body = stream.ToArray();
                }
                var session = context.Session;
                if (!context.Authorize(passiveProof, outgoing: true) ||
                    !CraftMessageCodec.EnsureWireFieldCoverage(subtype) ||
                    !CraftMessageCodec.TryEncode(session.LobbyId, session.HostSteamId, session.Epoch,
                        session.LocalActorSteamId, body, out var envelope) ||
                    !context.IsCurrent() || !CraftMessageCodec.EnsureWireFieldCoverage(subtype) ||
                    !context.Sequences.TryAdvance(sequence)) return false;
                NextSequence = context.Sequences.NextSequence;
                // A later event can invalidate an older candidate, but cannot
                // share its number. Rejected events retain their reservation.
                Func<bool> current = () => context.IsCurrent() &&
                    CraftMessageCodec.EnsureWireFieldCoverage(subtype) &&
                    (passiveProof == null || passiveProof()) && context.IsCurrent() &&
                    CraftMessageCodec.EnsureWireFieldCoverage(subtype) &&
                    context.Sequences.NextSequence == sequence + 1;
                return context.Host
                    ? context.Transport.BroadcastCraftSync(envelope, current)
                    : context.Transport.SendCraftSyncToHost(envelope, current);
            }
            catch (Exception ex)
            {
                if (context.IsCurrent()) WarnCraftSnapshot("Craft event publication deferred: " + ex.Message);
                return false;
            }
        }
    }
}
