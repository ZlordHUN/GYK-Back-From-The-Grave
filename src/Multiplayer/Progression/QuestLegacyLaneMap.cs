using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Who decides a legacy quest message today. Zero is the refused value.
    /// </summary>
    public enum QuestLegacyAuthority : byte
    {
        None = 0,

        /// <summary>The host captures its lists and receivers merge them monotonically.</summary>
        HostSnapshotMerge = 1,

        /// <summary>Whichever peer's native code ran first broadcasts, and every observer applies it.</summary>
        PeerBroadcast = 2,

        /// <summary>
        /// Only the host sends it: the host's commit of a quest request, which
        /// every observer applies once. A frame from any other peer is refused.
        /// </summary>
        HostCanonical = 3
    }

    /// <summary>
    /// Which parts of the ledger a legacy message touches. A flag set because
    /// the full snapshot carries all three and a task message also meets its
    /// NPC. Zero is the refused value.
    /// </summary>
    [Flags]
    public enum QuestLegacyEffects : byte
    {
        None = 0,
        Lifecycle = 1,
        TaskRank = 2,
        NpcMembership = 4
    }

    /// <summary>How the mod observes the native call that produces a legacy message.</summary>
    public enum QuestLegacyHookKind : byte
    {
        None = 0,
        Prefix = 1,
        Postfix = 2
    }

    /// <summary>
    /// One legacy QuestSync subtype and what it means in ledger terms. The
    /// transition list is the set the subtype can produce, in the order a
    /// single message produces them; it is copied on every read so a caller
    /// cannot edit the table.
    /// </summary>
    public sealed class QuestLegacyLaneRow
    {
        private readonly QuestLifecycleTransition[] produces;

        internal QuestLegacyLaneRow(
            byte subtype,
            string name,
            QuestLegacyAuthority authority,
            QuestLegacyEffects effects,
            QuestLegacyHookKind hook,
            string nativeType,
            string nativeMethod,
            QuestLifecycleTransition[] produces)
        {
            Subtype = subtype;
            Name = name;
            Authority = authority;
            Effects = effects;
            Hook = hook;
            NativeType = nativeType;
            NativeMethod = nativeMethod;
            this.produces = produces ?? Array.Empty<QuestLifecycleTransition>();
        }

        public byte Subtype { get; }
        public string Name { get; }
        public QuestLegacyAuthority Authority { get; }
        public QuestLegacyEffects Effects { get; }

        /// <summary>None for the snapshot, which a host timer and the join baseline send.</summary>
        public QuestLegacyHookKind Hook { get; }

        public string NativeType { get; }
        public string NativeMethod { get; }
        public int ProducesCount => produces.Length;

        public QuestLifecycleTransition GetProducedAt(int index)
        {
            return produces[index];
        }

        public QuestLifecycleTransition[] CopyProduces()
        {
            return (QuestLifecycleTransition[])produces.Clone();
        }

        public bool Produces(QuestLifecycleTransition transition)
        {
            for (int index = 0; index < produces.Length; index++)
            {
                if (produces[index] == transition)
                    return true;
            }

            return false;
        }
    }

    /// <summary>
    /// The closed mapping from the six QuestSync subtypes onto the lifecycle
    /// ledger, and who decides each one. Subtypes 4 and 5 are the host's
    /// announcements of a committed quest start or end; the members request
    /// them on the host command route.
    ///
    /// It is a declaration: the subtype numbers are repeated here (not read
    /// from QuestSync, which needs the game) and held equal to the source by a
    /// test.
    /// </summary>
    public static class QuestLegacyLaneMap
    {
        public const byte FullSync = 0;
        public const byte TaskState = 1;
        public const byte MetNpc = 2;
        public const byte RemoveNpc = 3;
        public const byte QuestStart = 4;
        public const byte QuestEnd = 5;

        /// <summary>The number of subtypes; a subtype at or above it is unknown.</summary>
        public const int Count = 6;

        private static readonly QuestLegacyLaneRow[] Rows =
        {
            // Host to client only: the envelope refuses subtype zero from anyone but the host.
            new QuestLegacyLaneRow(
                FullSync, "FullSync", QuestLegacyAuthority.HostSnapshotMerge,
                QuestLegacyEffects.Lifecycle | QuestLegacyEffects.TaskRank | QuestLegacyEffects.NpcMembership,
                QuestLegacyHookKind.None, string.Empty, string.Empty,
                new[] { QuestLifecycleTransition.AdoptLegacy }),
            // Members ask for a task on the host command route and set it locally at once; the host decides
            // it against the ledger and announces the commit. Native SetTaskState meets the NPC through
            // GetOrCreateNPC before it sets the rank.
            new QuestLegacyLaneRow(
                TaskState, "TaskState", QuestLegacyAuthority.HostCanonical,
                QuestLegacyEffects.TaskRank | QuestLegacyEffects.NpcMembership,
                QuestLegacyHookKind.Prefix, "GameSave", "SetTaskState", null),
            new QuestLegacyLaneRow(
                MetNpc, "MetNpc", QuestLegacyAuthority.PeerBroadcast, QuestLegacyEffects.NpcMembership,
                QuestLegacyHookKind.Prefix, "GameSave", "OnMetNPC", null),
            new QuestLegacyLaneRow(
                RemoveNpc, "RemoveNpc", QuestLegacyAuthority.PeerBroadcast, QuestLegacyEffects.NpcMembership,
                QuestLegacyHookKind.Prefix, "KnownNPCList", "RemoveNPC", null),
            // Members request a start on the host command route and do not run it. The host's native
            // start runs and is recorded in the ledger as host-originated; its commit is announced here.
            new QuestLegacyLaneRow(
                QuestStart, "QuestStart", QuestLegacyAuthority.HostCanonical, QuestLegacyEffects.Lifecycle,
                QuestLegacyHookKind.Prefix, "QuestSystem", "StartQuest",
                new[] { QuestLifecycleTransition.BeginStart, QuestLifecycleTransition.CommitStart }),
            // Members request an end on the host command route and do not run it; the host announces the commit.
            new QuestLegacyLaneRow(
                QuestEnd, "QuestEnd", QuestLegacyAuthority.HostCanonical, QuestLegacyEffects.Lifecycle,
                QuestLegacyHookKind.Prefix, "QuestSystem", "EndQuest",
                new[]
                {
                    QuestLifecycleTransition.BeginEnd,
                    QuestLifecycleTransition.CommitSuccess,
                    QuestLifecycleTransition.CommitFailure
                })
        };

        public static int RowCount => Rows.Length;

        public static QuestLegacyLaneRow GetRowAt(int index)
        {
            return Rows[index];
        }

        /// <summary>False, with a null row, for a subtype the table does not list.</summary>
        public static bool TryGetRow(byte subtype, out QuestLegacyLaneRow row)
        {
            row = null;
            if (subtype >= Rows.Length || Rows[subtype].Subtype != subtype)
                return false;
            row = Rows[subtype];
            return true;
        }

        /// <summary>
        /// The exact transitions one legacy message stands for, in order. A
        /// start is begin then commit; an end is begin then the commit its
        /// outcome names; the snapshot is one adoption per quest it lists. A
        /// subtype with no lifecycle effect, or an outcome the subtype cannot
        /// carry, is refused with an empty sequence.
        /// </summary>
        public static bool TryExpand(
            byte subtype,
            QuestLifecycleOutcome outcome,
            out QuestLifecycleTransition[] sequence)
        {
            sequence = Array.Empty<QuestLifecycleTransition>();
            switch (subtype)
            {
                case FullSync:
                    if (!QuestLifecyclePolicy.IsDefined(outcome))
                        return false;
                    sequence = new[] { QuestLifecycleTransition.AdoptLegacy };
                    return true;
                case QuestStart:
                    if (outcome != QuestLifecycleOutcome.None)
                        return false;
                    sequence = new[] { QuestLifecycleTransition.BeginStart, QuestLifecycleTransition.CommitStart };
                    return true;
                case QuestEnd:
                    if (outcome == QuestLifecycleOutcome.Success)
                    {
                        sequence = new[] { QuestLifecycleTransition.BeginEnd, QuestLifecycleTransition.CommitSuccess };
                        return true;
                    }
                    if (outcome == QuestLifecycleOutcome.Failure)
                    {
                        sequence = new[] { QuestLifecycleTransition.BeginEnd, QuestLifecycleTransition.CommitFailure };
                        return true;
                    }
                    return false;
                default:
                    return false;
            }
        }

        /// <summary>
        /// Checks the shipped table against its own rules. Meant to be called
        /// once before the table is trusted; a failure names the first fault.
        /// </summary>
        public static bool Validate(out string error)
        {
            return Validate(Rows, out error);
        }

        /// <summary>
        /// The table rules, applied to any row list so a test can prove each
        /// one refuses: subtypes run 0..Count-1 with no gap and no duplicate,
        /// names are present and unique, authority, effects and hook are
        /// defined, only the host snapshot has no native hook, and a row lists
        /// transitions exactly when it has a lifecycle effect.
        /// </summary>
        internal static bool Validate(IReadOnlyList<QuestLegacyLaneRow> rows, out string error)
        {
            error = null;
            if (rows == null || rows.Count != Count)
            {
                error = "the table must list exactly " + Count + " subtypes";
                return false;
            }

            var names = new HashSet<string>(StringComparer.Ordinal);
            for (int index = 0; index < rows.Count; index++)
            {
                QuestLegacyLaneRow row = rows[index];
                if (row == null)
                {
                    error = "row " + index + " is missing";
                    return false;
                }

                if (row.Subtype != index)
                {
                    error = "row " + index + " declares subtype " + row.Subtype + ": a gap or a duplicate";
                    return false;
                }

                if (string.IsNullOrEmpty(row.Name) || !names.Add(row.Name))
                {
                    error = "subtype " + index + " has a missing or repeated name";
                    return false;
                }

                if (row.Authority != QuestLegacyAuthority.HostSnapshotMerge &&
                    row.Authority != QuestLegacyAuthority.PeerBroadcast &&
                    row.Authority != QuestLegacyAuthority.HostCanonical)
                {
                    error = "subtype " + index + " has no defined authority";
                    return false;
                }

                const QuestLegacyEffects allEffects =
                    QuestLegacyEffects.Lifecycle | QuestLegacyEffects.TaskRank | QuestLegacyEffects.NpcMembership;
                if (row.Effects == QuestLegacyEffects.None || (row.Effects & ~allEffects) != 0)
                {
                    error = "subtype " + index + " has no defined effect";
                    return false;
                }

                bool hooked = row.Hook == QuestLegacyHookKind.Prefix || row.Hook == QuestLegacyHookKind.Postfix;
                bool namesNative = !string.IsNullOrEmpty(row.NativeType) && !string.IsNullOrEmpty(row.NativeMethod);
                bool namesNothing = string.IsNullOrEmpty(row.NativeType) && string.IsNullOrEmpty(row.NativeMethod);
                // A host-canonical row either names nothing (the snapshot) or names the native
                // entry a member's request takes over (the start and end, whose native hook routes).
                bool hostCanonicalHooked = row.Authority == QuestLegacyAuthority.HostCanonical && hooked && namesNative;
                if (row.Authority == QuestLegacyAuthority.PeerBroadcast
                    ? !(hooked && namesNative)
                    : !(hostCanonicalHooked || (row.Hook == QuestLegacyHookKind.None && namesNothing)))
                {
                    error = "subtype " + index + " does not name its native hook consistently";
                    return false;
                }

                bool lifecycle = (row.Effects & QuestLegacyEffects.Lifecycle) != 0;
                if (lifecycle != (row.ProducesCount != 0))
                {
                    error = "subtype " + index + " lists transitions without a lifecycle effect, or the reverse";
                    return false;
                }

                for (int first = 0; first < row.ProducesCount; first++)
                {
                    QuestLifecycleTransition transition = row.GetProducedAt(first);
                    if (!QuestLifecyclePolicy.IsDefined(transition))
                    {
                        error = "subtype " + index + " lists an undefined transition";
                        return false;
                    }

                    for (int second = first + 1; second < row.ProducesCount; second++)
                    {
                        if (row.GetProducedAt(second) == transition)
                        {
                            error = "subtype " + index + " lists a transition twice";
                            return false;
                        }
                    }
                }
            }

            return true;
        }
    }
}
