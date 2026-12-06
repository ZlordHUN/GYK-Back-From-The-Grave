using System;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// One-shot suppression for the historical NPC-creating FlowScript of a catalogue-only technology repair.
    /// Ordinary purchases never enter this scope, so their native ApplyTech scripts keep running.
    /// </summary>
    internal static class StoryTechnologyRepairFlow
    {
        private readonly struct RepairRow
        {
            internal RepairRow(string technologyId, string flowScript, string affectedNpcId)
            {
                TechnologyId = technologyId;
                FlowScript = flowScript;
                AffectedNpcId = affectedNpcId;
            }

            internal string TechnologyId { get; }
            internal string FlowScript { get; }
            internal string AffectedNpcId { get; }
        }

        // These are the three Better Save Soul technologies whose ApplyTech scripts set a task on a retired NPC.
        // Keep the technology, FlowScript and NPC together so a changed definition fails closed at the repair call site.
        private static readonly RepairRow[] RepairRows =
        {
            new RepairRow("soul_sins_2", "tech_soul_sins_2", "npc_smiler"),
            new RepairRow("soul_sins_3", "tech_soul_sins_3", "npc_euric"),
            new RepairRow("soul_sins_4", "tech_soul_sins_4", "npc_euric"),
        };

        [ThreadStatic]
        private static Scope active;

        [ThreadStatic]
        private static UnlockFrame activeUnlock;

        private static volatile bool applyTechFlowSuppressionReady;
        private static bool unavailableRepairWarningLogged;

        /// <summary>
        /// A missing-NPC catalogue repair is admitted only after Harmony validated and installed the exact ApplyTech
        /// call-site wrapper. A missing or changed native shape leaves ordinary game behavior intact and defers repair.
        /// </summary>
        internal static bool IsApplyTechFlowSuppressionReady => applyTechFlowSuppressionReady;

        internal static void SetApplyTechFlowSuppressionReady(bool ready)
        {
            applyTechFlowSuppressionReady = ready;
        }

        internal static bool TryMarkUnavailableRepairWarning()
        {
            if (unavailableRepairWarningLogged) return false;
            unavailableRepairWarningLogged = true;
            return true;
        }

        /// <summary>
        /// Enters the exact native GameSave.UnlockTech call. Nested unlocks push a non-repair frame so callbacks for
        /// another technology or save keep their ordinary TechSync events.
        /// </summary>
        internal static UnlockFrame EnterNativeUnlock(object save, string technologyId)
        {
            Scope scope = active;
            bool isCatalogRepair = activeUnlock == null && scope != null && !scope.IsDisposed &&
                scope.IsBoundToNativeUnlock(save, technologyId);
            var frame = new UnlockFrame(activeUnlock, isCatalogRepair ? scope : null, save, technologyId);
            activeUnlock = frame;
            return frame;
        }

        /// <summary>Whether the current native unlock is this repair's exact GameSave and technology.</summary>
        internal static bool IsCatalogRepairUnlock(object save, string technologyId)
        {
            UnlockFrame frame = activeUnlock;
            return frame != null && !frame.IsDisposed && ReferenceEquals(activeUnlock, frame) &&
                frame.IsCatalogRepair && ReferenceEquals(frame.Save, save) &&
                string.Equals(frame.TechnologyId, technologyId, StringComparison.Ordinal);
        }

        /// <summary>
        /// Used only by the transpiled call inside TechDefinition.ApplyTech. A direct story RunFlowScript cannot
        /// consume a repair's one-shot allowance, even if its name matches.
        /// </summary>
        internal static bool ShouldSuppressApplyTechFlow(object technology, string flowScript)
        {
            UnlockFrame frame = activeUnlock;
            Scope scope = frame?.RepairScope;
            return scope != null && frame.IsCatalogRepair && scope.TryConsume(technology, flowScript);
        }

        internal static bool IsCatalogRepairTechnology(string technologyId)
        {
            if (string.IsNullOrEmpty(technologyId)) return false;
            for (int i = 0; i < RepairRows.Length; i++)
                if (string.Equals(RepairRows[i].TechnologyId, technologyId, StringComparison.Ordinal))
                    return true;
            return false;
        }

        /// <summary>A missing-NPC technology repair is campaign-owned: offline or host may run it, a member may not.</summary>
        internal static bool CanRepairMissingNpcTechnology(bool onlineCoopEnabled, bool isHost) =>
            !onlineCoopEnabled || isHost;

        /// <summary>Gets the affected NPC only for an exact technology and native flowscript pair.</summary>
        internal static bool TryGetAffectedNpc(
            string technologyId, string flowScript, out string affectedNpcId)
        {
            affectedNpcId = null;
            if (string.IsNullOrEmpty(technologyId) || string.IsNullOrEmpty(flowScript))
                return false;
            for (int i = 0; i < RepairRows.Length; i++)
            {
                RepairRow row = RepairRows[i];
                if (!string.Equals(row.TechnologyId, technologyId, StringComparison.Ordinal) ||
                    !string.Equals(row.FlowScript, flowScript, StringComparison.Ordinal))
                    continue;
                affectedNpcId = row.AffectedNpcId;
                return true;
            }
            return false;
        }

        /// <summary>
        /// Opens a repair scope only for one exact definition, one missing affected NPC and a current captured
        /// operation. The callback must bind the game, save, balance, technology object, campaign authority and
        /// active session. The scope suppresses only its exact FlowScript, at most once.
        /// </summary>
        internal static bool TryBeginCatalogRepair(
            object game,
            object save,
            object balance,
            object technology,
            string technologyId,
            string flowScript,
            bool affectedNpcMissing,
            Func<bool> isCurrent,
            out Scope scope)
        {
            scope = null;
            if (game == null || save == null || balance == null || technology == null ||
                !affectedNpcMissing || isCurrent == null ||
                !TryGetAffectedNpc(technologyId, flowScript, out _) ||
                !ReadCurrent(isCurrent))
                return false;

            scope = new Scope(active, game, save, balance, technology,
                technologyId, flowScript, isCurrent);
            active = scope;
            return true;
        }

        private static bool ReadCurrent(Func<bool> isCurrent)
        {
            try { return isCurrent(); }
            catch (Exception) { return false; }
        }

        internal sealed class Scope : IDisposable
        {
            private readonly Scope previous;
            private readonly object game;
            private readonly object save;
            private readonly object balance;
            private readonly object technology;
            private readonly string technologyId;
            private readonly string flowScript;
            private readonly Func<bool> isCurrent;
            private bool consumed;
            private bool disposed;

            internal Scope(
                Scope previous,
                object game,
                object save,
                object balance,
                object technology,
                string technologyId,
                string flowScript,
                Func<bool> isCurrent)
            {
                this.previous = previous;
                this.game = game;
                this.save = save;
                this.balance = balance;
                this.technology = technology;
                this.technologyId = technologyId;
                this.flowScript = flowScript;
                this.isCurrent = isCurrent;
            }

            internal bool IsDisposed => disposed;

            internal bool IsStillCurrent
            {
                get
                {
                    return !disposed && ReferenceEquals(active, this) && ReadCurrent(isCurrent);
                }
            }

            internal bool IsBoundTo(
                object candidateGame,
                object candidateSave,
                object candidateBalance,
                object candidateTechnology,
                string candidateTechnologyId,
                string candidateFlowScript)
            {
                return ReferenceEquals(game, candidateGame) &&
                    ReferenceEquals(save, candidateSave) &&
                    ReferenceEquals(balance, candidateBalance) &&
                    ReferenceEquals(technology, candidateTechnology) &&
                    string.Equals(technologyId, candidateTechnologyId, StringComparison.Ordinal) &&
                    string.Equals(flowScript, candidateFlowScript, StringComparison.Ordinal);
            }

            internal bool IsBoundToNativeUnlock(object candidateSave, string candidateTechnologyId)
            {
                return ReferenceEquals(save, candidateSave) &&
                    string.Equals(technologyId, candidateTechnologyId, StringComparison.Ordinal);
            }

            internal bool TryConsume(object candidateTechnology, string candidateFlowScript)
            {
                if (disposed || consumed || !ReferenceEquals(active, this) ||
                    !ReferenceEquals(technology, candidateTechnology) ||
                    !string.Equals(flowScript, candidateFlowScript, StringComparison.Ordinal))
                    return false;
                consumed = true;
                return true;
            }

            public void Dispose()
            {
                if (disposed) return;
                disposed = true;
                if (!ReferenceEquals(active, this)) return;
                Scope restored = previous;
                while (restored != null && restored.IsDisposed)
                    restored = restored.previous;
                active = restored;
            }
        }

        internal sealed class UnlockFrame : IDisposable
        {
            private readonly UnlockFrame previous;
            private bool disposed;

            internal UnlockFrame(UnlockFrame previous, Scope repairScope, object save, string technologyId)
            {
                this.previous = previous;
                RepairScope = repairScope;
                Save = save;
                TechnologyId = technologyId;
            }

            internal Scope RepairScope { get; }
            internal object Save { get; }
            internal string TechnologyId { get; }
            internal bool IsCatalogRepair => RepairScope != null;
            internal bool IsDisposed => disposed;

            public void Dispose()
            {
                if (disposed) return;
                disposed = true;
                if (!ReferenceEquals(activeUnlock, this)) return;
                UnlockFrame restored = previous;
                while (restored != null && restored.IsDisposed)
                    restored = restored.previous;
                activeUnlock = restored;
            }
        }
    }
}
