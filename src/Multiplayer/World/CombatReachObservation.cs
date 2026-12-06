using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>Which combat receive the host observed. The names are the log's, not the wire's.</summary>
    internal enum CombatReachKind : byte
    {
        None = 0,
        HitReaction = 1,
        HpChange = 2,
        DeathClaim = 3,
        DropClaim = 4,

        /// <summary>A melee hit on a shared mob that the host's arbitration applied.</summary>
        SharedHit = 5
    }

    /// <summary>
    /// What the host's measurement of a sender's reach says. Only
    /// <see cref="Beyond"/> and <see cref="NonFinite"/> are recorded.
    /// </summary>
    internal enum CombatReachVerdict : byte
    {
        /// <summary>The host could not place the sender's avatar, so nothing is measured.</summary>
        NotMeasured = 0,

        /// <summary>At or inside the bound, inclusive.</summary>
        Within = 1,

        /// <summary>Strictly beyond the bound.</summary>
        Beyond = 2,

        /// <summary>A coordinate of either position is NaN or infinite.</summary>
        NonFinite = 3
    }

    /// <summary>
    /// The observation the host writes for a combat receive whose sender stands
    /// further from the target than <see cref="InteractionAdmissionPolicy.DefaultMaximumRange"/>.
    ///
    /// Observe only. Nothing here refuses a frame, and no caller uses a verdict
    /// to decide anything. The bound is the uncalibrated figure from the
    /// interaction admission policy, and a remote avatar's position trails the
    /// player's, so a live session must calibrate it before any combat receive
    /// is refused for reach.
    /// </summary>
    internal static class CombatReachObservation
    {
        /// <summary>The same uncalibrated bound the interaction observation uses.</summary>
        public const float MaximumRange = InteractionAdmissionPolicy.DefaultMaximumRange;

        /// <summary>Peers the log tracks at once. A further peer is not logged, and nothing is evicted for it.</summary>
        public const int MaximumPeers = 8;

        /// <summary>Lines one peer may write in one session before its lines stop.</summary>
        public const int MaximumLinesPerPeer = 8;

        /// <summary>The longest target text a line carries.</summary>
        public const int MaximumTargetLength = 64;

        /// <summary>
        /// Measures the sender's avatar against the target in the plane. The
        /// comparison is on squares, inclusive of the bound, as the interaction
        /// policy compares it. An unplaced avatar is not measured.
        /// </summary>
        public static CombatReachVerdict Measure(
            bool located,
            float actorX,
            float actorY,
            float targetX,
            float targetY,
            out double distance)
        {
            distance = 0.0;
            if (!located)
                return CombatReachVerdict.NotMeasured;

            if (!IsFinite(actorX) || !IsFinite(actorY) ||
                !IsFinite(targetX) || !IsFinite(targetY))
            {
                return CombatReachVerdict.NonFinite;
            }

            // Widened before squaring, as in InteractionAdmissionPolicy, so
            // two far-apart finite positions cannot overflow into a false answer.
            double deltaX = (double)actorX - targetX;
            double deltaY = (double)actorY - targetY;
            double squared = (deltaX * deltaX) + (deltaY * deltaY);
            distance = Math.Sqrt(squared);

            double range = MaximumRange;
            return squared > range * range
                ? CombatReachVerdict.Beyond
                : CombatReachVerdict.Within;
        }

        /// <summary>Whether a verdict is written to the log.</summary>
        public static bool ShouldRecord(CombatReachVerdict verdict)
        {
            return verdict == CombatReachVerdict.Beyond ||
                verdict == CombatReachVerdict.NonFinite;
        }

        /// <summary>The fixed name of a kind, for the log.</summary>
        public static string GetKindName(CombatReachKind kind)
        {
            switch (kind)
            {
                case CombatReachKind.HitReaction:
                    return "hit_reaction";
                case CombatReachKind.HpChange:
                    return "hp_change";
                case CombatReachKind.DeathClaim:
                    return "death_claim";
                case CombatReachKind.DropClaim:
                    return "drop_claim";
                case CombatReachKind.SharedHit:
                    return "shared_hit";
                default:
                    return "unknown_kind";
            }
        }

        /// <summary>
        /// One fixed-format line for a recorded verdict. The target text is
        /// bounded and holds printable ASCII only, so a peer's string cannot
        /// break the line. The distance is "unknown" for a non-finite position.
        /// </summary>
        public static string Describe(
            CombatReachKind kind,
            ulong senderSteamId,
            long targetUniqueId,
            string targetObjId,
            CombatReachVerdict verdict,
            double distance)
        {
            string code = verdict == CombatReachVerdict.NonFinite
                ? "reach_non_finite"
                : "reach_beyond";
            string shownDistance = verdict == CombatReachVerdict.NonFinite
                ? "unknown"
                : distance.ToString("F1", CultureInfo.InvariantCulture);

            return "Observed a combat " + GetKindName(kind) + " outside its reach (" + code + "): sender " +
                senderSteamId.ToString(CultureInfo.InvariantCulture) +
                ", target uid " + targetUniqueId.ToString(CultureInfo.InvariantCulture) +
                " obj '" + Bounded(targetObjId) + "'" +
                ", distance " + shownDistance + "; observed, not enforced";
        }

        /// <summary>
        /// Printable ASCII only, cut at <see cref="MaximumTargetLength"/> with
        /// "..." after the cut. A null text reads as empty.
        /// </summary>
        internal static string Bounded(string text)
        {
            if (string.IsNullOrEmpty(text))
                return string.Empty;

            var builder = new StringBuilder(Math.Min(text.Length, MaximumTargetLength) + 3);
            int limit = Math.Min(text.Length, MaximumTargetLength);
            for (int i = 0; i < limit; i++)
            {
                char c = text[i];
                builder.Append(c >= ' ' && c <= '~' ? c : '?');
            }

            if (text.Length > MaximumTargetLength)
                builder.Append("...");
            return builder.ToString();
        }

        private static bool IsFinite(float value)
        {
            return !float.IsNaN(value) && !float.IsInfinity(value);
        }
    }

    /// <summary>
    /// What the host measured of one peer's shared hits this session: how far the sender's avatar stood from the
    /// mob each applied hit landed on. It is a record for the live calibration of the reach bound and nothing
    /// reads it to decide a hit. Counts stop at <see cref="int.MaxValue"/> instead of wrapping.
    /// </summary>
    internal sealed class CombatReachCalibration
    {
        /// <summary>Hits whose positions the host placed and measured, inside or beyond the bound.</summary>
        public int Measured;

        /// <summary>Of <see cref="Measured"/>, the hits strictly beyond the bound.</summary>
        public int Beyond;

        /// <summary>Hits with a coordinate that is NaN or infinite, so no distance exists.</summary>
        public int NonFinite;

        /// <summary>Hits whose sender the host could not place, so nothing was measured.</summary>
        public int Unplaced;

        /// <summary>The farthest measured distance, in world units.</summary>
        public double Farthest;

        /// <summary>The sum of the measured distances, for the mean.</summary>
        public double DistanceSum;

        /// <summary>Every hit recorded, whether or not it was measured.</summary>
        public long Hits => (long)Measured + NonFinite + Unplaced;
    }

    /// <summary>
    /// The per-peer table of <see cref="CombatReachCalibration"/>. It tracks at most
    /// <see cref="CombatReachObservation.MaximumPeers"/> peers, never evicts one for another, and writes at most
    /// <see cref="MaximumSummaryLines"/> summary lines a session. A peer's record is taken out when the peer is
    /// released (it left, or was declared lost) and the rest at the session end, each written as one line.
    ///
    /// Not synchronized: the owner runs it on the receive thread only.
    /// </summary>
    internal static class CombatReachCalibrations
    {
        /// <summary>Summary lines the owner may write in one session.</summary>
        public const int MaximumSummaryLines = 32;

        /// <summary>
        /// Counts one applied hit for the peer. False, and nothing counted, for the null identity, a missing
        /// table, or a new peer when the table is full. A measured verdict with a distance that is not a finite
        /// non-negative number counts as non-finite.
        /// </summary>
        public static bool TryRecord(
            Dictionary<ulong, CombatReachCalibration> table,
            ulong peerSteamId,
            CombatReachVerdict verdict,
            double distance)
        {
            if (table == null || peerSteamId == 0UL)
                return false;

            if (!table.TryGetValue(peerSteamId, out CombatReachCalibration record))
            {
                if (table.Count >= CombatReachObservation.MaximumPeers)
                    return false;
                record = new CombatReachCalibration();
                table[peerSteamId] = record;
            }

            bool measured = verdict == CombatReachVerdict.Within || verdict == CombatReachVerdict.Beyond;
            if (measured && (double.IsNaN(distance) || double.IsInfinity(distance) || distance < 0.0))
                verdict = CombatReachVerdict.NonFinite;

            switch (verdict)
            {
                case CombatReachVerdict.Within:
                case CombatReachVerdict.Beyond:
                    Count(ref record.Measured);
                    if (verdict == CombatReachVerdict.Beyond)
                        Count(ref record.Beyond);
                    record.DistanceSum += distance;
                    if (distance > record.Farthest)
                        record.Farthest = distance;
                    break;
                case CombatReachVerdict.NonFinite:
                    Count(ref record.NonFinite);
                    break;
                default:
                    Count(ref record.Unplaced);
                    break;
            }

            return true;
        }

        /// <summary>
        /// Takes the peer's record out of the table. False, with a null record, when the peer has none.
        /// </summary>
        public static bool TryRelease(
            Dictionary<ulong, CombatReachCalibration> table,
            ulong peerSteamId,
            out CombatReachCalibration record)
        {
            record = null;
            if (table == null || !table.TryGetValue(peerSteamId, out record))
                return false;
            table.Remove(peerSteamId);
            return true;
        }

        /// <summary>One fixed-format line for a peer's record. Numbers only, so a peer's text cannot reach it.</summary>
        public static string Describe(ulong senderSteamId, CombatReachCalibration record)
        {
            if (record == null)
                return string.Empty;

            string farthest = record.Measured > 0
                ? record.Farthest.ToString("F1", CultureInfo.InvariantCulture)
                : "none";
            string mean = record.Measured > 0
                ? (record.DistanceSum / record.Measured).ToString("F1", CultureInfo.InvariantCulture)
                : "none";
            return "Shared-hit reach calibration for sender " +
                senderSteamId.ToString(CultureInfo.InvariantCulture) +
                ": " + record.Hits.ToString(CultureInfo.InvariantCulture) + " hits, " +
                record.Measured.ToString(CultureInfo.InvariantCulture) + " measured, " +
                record.Beyond.ToString(CultureInfo.InvariantCulture) + " beyond the " +
                CombatReachObservation.MaximumRange.ToString("F0", CultureInfo.InvariantCulture) + "-unit bound, " +
                record.NonFinite.ToString(CultureInfo.InvariantCulture) + " non-finite, " +
                record.Unplaced.ToString(CultureInfo.InvariantCulture) + " unplaced, farthest " + farthest +
                ", mean " + mean + "; observed, not enforced";
        }

        private static void Count(ref int counter)
        {
            if (counter < int.MaxValue)
                counter++;
        }
    }

    /// <summary>
    /// The per-peer line budget for the reach observation. The table maps a
    /// peer to the lines it has written this session. A peer whose entry is
    /// released (it left, or was declared lost) or cleared (the session ended)
    /// has no entry left, so its budget starts again only when it returns as a
    /// new member.
    ///
    /// Not synchronized: the owner runs it on the receive thread only.
    /// </summary>
    internal static class CombatReachLog
    {
        /// <summary>
        /// Takes one line for the peer, or returns false, counting nothing, when
        /// the peer has used its budget, when the table is full of other peers,
        /// or when the peer is the null identity.
        /// </summary>
        public static bool TryTake(Dictionary<ulong, int> lines, ulong peerSteamId)
        {
            if (lines == null || peerSteamId == 0UL)
                return false;

            if (lines.TryGetValue(peerSteamId, out int written))
            {
                if (written >= CombatReachObservation.MaximumLinesPerPeer)
                    return false;
                lines[peerSteamId] = written + 1;
                return true;
            }

            if (lines.Count >= CombatReachObservation.MaximumPeers)
                return false;
            lines[peerSteamId] = 1;
            return true;
        }

        /// <summary>Releases one peer's entry. Called when the peer departs.</summary>
        public static void Forget(Dictionary<ulong, int> lines, ulong peerSteamId)
        {
            if (lines == null)
                return;
            lines.Remove(peerSteamId);
        }
    }
}
