using System;
using System.Threading;
using GraveyardKeeperCoop.Multiplayer.Persistence;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Retains one code-owned local own-install enrollment for the active typed
    /// world. This is a lifetime row, not a campaign census, sealed cut, or
    /// publication capability.
    /// </summary>
    internal static class ActiveCampaignEnrollmentCoordinator
    {
        internal sealed class Registration
        {
            private readonly JoinerProfileManager owner;
            private readonly object receipt;
            private readonly object facts;
            private int retired;

            // The registration object itself is the exact coordinator
            // incarnation. A same-shaped successor cannot adopt this identity.
            internal readonly object Incarnation = new object();

            internal Registration(JoinerProfileManager owner, object receipt,
                object facts)
            {
                this.owner = owner;
                this.receipt = receipt;
                this.facts = facts;
            }

            internal bool BelongsTo(JoinerProfileManager expectedOwner,
                object expectedReceipt) =>
                ReferenceEquals(owner, expectedOwner) &&
                ReferenceEquals(receipt, expectedReceipt);

            internal bool IsBoundToSession(SteamP2PManager transport,
                Operations.ActorOperationSessionBinding session) =>
                owner != null && owner.IsActiveCampaignEnrollmentFactsBoundToSession(
                    facts, transport, session);

            internal bool IsLifetimeCurrent() =>
                Volatile.Read(ref retired) == 0 && owner != null &&
                owner.IsActiveCampaignEnrollmentFactsCurrent(facts) &&
                IsLifetimePassiveCurrent(allowCompletedReceipt: true) &&
                Volatile.Read(ref retired) == 0;

            internal bool IsLifetimePassiveCurrent(bool allowCompletedReceipt) =>
                Volatile.Read(ref retired) == 0 && owner != null &&
                owner.IsPassiveActiveCampaignEnrollmentReceiptCurrent(
                    facts, receipt, allowCompletedReceipt) &&
                Volatile.Read(ref retired) == 0;

            internal bool TryGetControlTarget(bool allowCompletedReceipt,
                out BaseCharacterComponent controlTarget)
            {
                controlTarget = null;
                return Volatile.Read(ref retired) == 0 && owner != null &&
                    owner.TryGetPassiveActiveCampaignEnrollmentControlTarget(
                        facts, receipt, allowCompletedReceipt,
                        out controlTarget) &&
                    Volatile.Read(ref retired) == 0;
            }

            internal bool IsCurrentForAttempt(GameLoadSync loadSync,
                object cycle, WorldEntryLoadAttempt attempt) =>
                owner != null &&
                owner.IsActiveCampaignEnrollmentFactsCurrentForAttempt(
                    facts, loadSync, cycle, attempt);

            internal void RetireOwnedStartupBinding() =>
                owner?.RetireActiveCampaignEnrollmentBinding(facts, this);

            /// <summary>
            /// Reads the campaign's current committed head through the owner's
            /// enrollment fence. Callback-capable: never call while holding the
            /// coordinator lock.
            /// </summary>
            internal bool TryReadCampaignHead(out CampaignRevisionReference head,
                out string error)
            {
                head = null;
                error = "active campaign enrollment is unavailable";
                return owner != null && Volatile.Read(ref retired) == 0 &&
                    owner.TryReadActiveCampaignHead(facts, out head, out error);
            }

            /// <summary>
            /// Reads the head this registration can authenticate for an admitted
            /// operation (the store head for a local-store enrollment, the exact
            /// received reference for a received-entry one). Callback-capable:
            /// never call while holding the coordinator lock.
            /// </summary>
            internal bool TryReadOperationHead(out CampaignRevisionReference head,
                out string error)
            {
                head = null;
                error = "active campaign enrollment is unavailable";
                return owner != null && Volatile.Read(ref retired) == 0 &&
                    owner.TryReadActiveCampaignHeadView(facts, out head, out error);
            }

            /// <summary>
            /// The checkpoint this registration installed and one character's
            /// record digest in it (see
            /// <see cref="JoinerProfileManager.TryReadActiveCampaignInstalledEvidence"/>).
            /// Passive; never call while holding the coordinator lock.
            /// </summary>
            internal bool TryReadInstalledEvidence(ulong steamId,
                out CampaignRevisionReference installed, out byte[] recordDigest,
                out string error)
            {
                installed = null;
                recordDigest = null;
                error = "active campaign enrollment is unavailable";
                return owner != null && Volatile.Read(ref retired) == 0 &&
                    owner.TryReadActiveCampaignInstalledEvidence(facts, steamId,
                        out installed, out recordDigest, out error) &&
                    Volatile.Read(ref retired) == 0;
            }

            internal bool IsRetired => Volatile.Read(ref retired) != 0;

            internal void MarkRetired() => Interlocked.Exchange(ref retired, 1);
        }

        private static readonly object Sync = new object();
        private static Registration current;

        /// <summary>
        /// Registers only facts sealed by JoinerProfileManager from its actual
        /// private SpawnPromoted receipt. It never accepts caller-authored
        /// readiness booleans, delegates, or a synthetic local-host source.
        /// </summary>
        internal static bool TryRegisterOwnInstall(JoinerProfileManager owner,
            object receipt, out object opaqueRegistration)
        {
            opaqueRegistration = null;
            if (owner == null || receipt == null ||
                !owner.TryCaptureActiveCampaignEnrollmentFacts(receipt,
                    out object facts))
                return false;

            var candidate = new Registration(owner, receipt, facts);
            if (!candidate.IsLifetimeCurrent()) return false;

            // Validation crosses Steam/session callbacks. Never call it while
            // holding Sync, and retire only the exact object we observed.
            for (int pass = 0; pass < 4; pass++)
            {
                Registration existing;
                lock (Sync) existing = current;

                if (existing != null)
                {
                    bool existingCurrent = existing.IsLifetimeCurrent();
                    if (existingCurrent)
                    {
                        if (existing.BelongsTo(owner, receipt) &&
                            IsCurrentRegistration(existing))
                        {
                            opaqueRegistration = existing;
                            return true;
                        }
                        return false;
                    }

                    RetireExact(existing);
                    continue;
                }

                if (!candidate.IsLifetimeCurrent()) return false;
                lock (Sync)
                {
                    if (current != null) continue;
                    current = candidate;
                }

                if (IsCurrentRegistration(candidate))
                {
                    opaqueRegistration = candidate;
                    return true;
                }
                RetireExact(candidate);
                return false;
            }

            return false;
        }

        internal static bool IsCurrent(object opaqueRegistration,
            JoinerProfileManager owner, object receipt)
        {
            if (!(opaqueRegistration is Registration registration) ||
                !registration.BelongsTo(owner, receipt))
                return false;
            return IsCurrentRegistration(registration);
        }

        internal static bool IsCurrentForReceipt(JoinerProfileManager owner,
            object receipt)
        {
            Registration observed;
            lock (Sync) observed = current;
            if (observed == null || !observed.BelongsTo(owner, receipt))
                return false;

            if (observed.IsRetired || !observed.IsLifetimeCurrent() ||
                !observed.IsLifetimePassiveCurrent(
                    allowCompletedReceipt: true))
            {
                RetireExact(observed);
                return false;
            }

            lock (Sync)
                return ReferenceEquals(current, observed) &&
                    !observed.IsRetired &&
                    observed.IsLifetimePassiveCurrent(
                        allowCompletedReceipt: true);
        }

        internal static bool IsCurrentForAttempt(object opaqueRegistration,
            JoinerProfileManager owner, object receipt, GameLoadSync loadSync,
            object cycle, WorldEntryLoadAttempt attempt)
        {
            if (!(opaqueRegistration is Registration registration) ||
                !registration.BelongsTo(owner, receipt) ||
                registration.IsRetired)
                return false;

            Registration observed;
            lock (Sync) observed = current;
            if (!ReferenceEquals(observed, registration) ||
                !registration.IsCurrentForAttempt(loadSync, cycle, attempt))
                return false;

            // The owner check above may cross Steam/session callbacks. Close
            // over the exact registration and pair after those callbacks.
            lock (Sync)
                return ReferenceEquals(current, registration) &&
                    !registration.IsRetired &&
                    registration.IsLifetimePassiveCurrent(
                        allowCompletedReceipt: true) &&
                    ReferenceEquals(GameLoadSync.Instance, loadSync) &&
                    loadSync.OwnsNativeWorldEntryCycle(cycle, attempt);
        }

        internal static bool IsCurrentPassive(object opaqueRegistration,
            JoinerProfileManager owner, object receipt,
            bool allowCompletedReceipt)
        {
            if (!(opaqueRegistration is Registration registration) ||
                !registration.BelongsTo(owner, receipt) ||
                registration.IsRetired)
                return false;

            Registration observed;
            lock (Sync) observed = current;
            if (!ReferenceEquals(observed, registration) ||
                !registration.IsLifetimePassiveCurrent(allowCompletedReceipt))
                return false;

            lock (Sync)
                return ReferenceEquals(current, registration) &&
                    !registration.IsRetired;
        }

        /// <summary>
        /// The installed checkpoint of the exact registered enrollment and
        /// <paramref name="steamId"/>'s record digest in it, for the world-entry
        /// barrier's receipt. The registration must be the one this coordinator
        /// holds, belong to the given owner and receipt, and stay current across
        /// the read. A description of the installed source only.
        /// </summary>
        internal static bool TryReadInstalledReceiptEvidence(
            object opaqueRegistration, JoinerProfileManager owner, object receipt,
            ulong steamId, out CampaignRevisionReference installed,
            out byte[] recordDigest, out string error)
        {
            installed = null;
            recordDigest = null;
            error = "no active campaign enrollment";
            if (!(opaqueRegistration is Registration registration) ||
                !registration.BelongsTo(owner, receipt) || registration.IsRetired)
                return false;

            Registration observed;
            lock (Sync) observed = current;
            if (!ReferenceEquals(observed, registration))
            {
                error = "the active campaign enrollment was replaced";
                return false;
            }

            // The read is passive, but it still closes over the registration.
            if (!registration.TryReadInstalledEvidence(steamId, out installed,
                    out recordDigest, out error))
            {
                installed = null;
                recordDigest = null;
                return false;
            }

            lock (Sync)
            {
                if (ReferenceEquals(current, registration) && !registration.IsRetired)
                    return true;
            }
            installed = null;
            recordDigest = null;
            error = "the active campaign enrollment was replaced during the read";
            return false;
        }

        internal static bool TryGetCurrentControlTarget(
            object opaqueRegistration, JoinerProfileManager owner,
            object receipt, bool allowCompletedReceipt,
            out BaseCharacterComponent controlTarget)
        {
            controlTarget = null;
            if (!(opaqueRegistration is Registration registration) ||
                !registration.BelongsTo(owner, receipt) ||
                registration.IsRetired)
                return false;

            Registration observed;
            lock (Sync) observed = current;
            if (!ReferenceEquals(observed, registration) ||
                !registration.TryGetControlTarget(allowCompletedReceipt,
                    out controlTarget))
                return false;

            lock (Sync)
                return ReferenceEquals(current, registration) &&
                    !registration.IsRetired && controlTarget != null;
        }

        /// <summary>
        /// Retires only a registration whose immutable source facts belong to
        /// the exact application session being torn down. Same-world load
        /// cycle resets intentionally do not call this path.
        /// </summary>
        internal static void RetireForSession(SteamP2PManager transport,
            Operations.ActorOperationSessionBinding session)
        {
            if (transport == null || session == null) return;
            Registration observed;
            lock (Sync) observed = current;
            if (observed != null && observed.IsBoundToSession(transport, session))
                RetireExact(observed);
        }

        internal static void RetireExactEnrollment(object opaqueRegistration)
        {
            if (opaqueRegistration is Registration registration)
                RetireExact(registration);
        }

        /// <summary>
        /// Reads the current committed head for the active enrollment. The
        /// admitted reference is not reused as the answer: the owner re-reads the
        /// selected store's head under its leases and rechecks the enrollment
        /// fence. This is a head reader, not mutation or session authority.
        /// </summary>
        internal static bool TryReadCurrentCampaignHead(
            out CampaignRevisionReference head, out string error)
        {
            head = null;
            error = "no active campaign enrollment";
            Registration observed;
            lock (Sync) observed = current;
            if (observed == null || observed.IsRetired) return false;

            // The read crosses Steam/storage callbacks; never hold Sync here.
            if (!observed.TryReadCampaignHead(out head, out error))
            {
                head = null;
                return false;
            }

            lock (Sync)
            {
                if (ReferenceEquals(current, observed) && !observed.IsRetired)
                    return true;
            }
            head = null;
            error = "the active campaign enrollment was replaced during the head read";
            return false;
        }

        /// <summary>
        /// Captures the typed-campaign evidence of one admitted gameplay
        /// operation. The registration is reached only through the exact
        /// transport and session the operation lease already authenticated; a
        /// registration bound to any other transport or session is invisible
        /// here, and the registration itself never leaves the coordinator. The
        /// head is read through the enrollment's own fence and is returned as
        /// admission evidence only.
        /// <para>
        /// <see cref="CampaignOperationBindingStatus.NoTypedCampaign"/> means no
        /// enrollment is bound to this session, so the caller keeps its
        /// context-only validation. An enrollment that is bound but whose head
        /// cannot be authenticated is <see cref="CampaignOperationBindingStatus.Refused"/>,
        /// never "no campaign". The read may cross storage callbacks; never call
        /// it while holding the coordinator lock.
        /// </para>
        /// </summary>
        /// <summary>
        /// Why the last session head read or binding capture was refused (log
        /// text only; never consulted for a decision).
        /// </summary>
        internal static string LastHeadReadRefusal { get; private set; }

        internal static CampaignOperationBindingStatus TryCaptureSessionHeadBinding(
            SteamP2PManager transport, Operations.ActorOperationSessionBinding session,
            out CampaignOperationBinding binding) =>
            TryCaptureSessionHeadBinding(transport, session,
                ignoreEndedLifetime: false, out binding);

        /// <summary>
        /// The capture an install uses. A character install creates the successor
        /// of an enrollment whose world was replaced, so a registration whose
        /// lifetime has already ended (and that nothing has retired yet) is not a
        /// typed campaign for it: it reports
        /// <see cref="CampaignOperationBindingStatus.NoTypedCampaign"/> instead of
        /// refusing the install. A registration that is still current but whose head
        /// cannot be read stays <see cref="CampaignOperationBindingStatus.Refused"/>.
        /// Steady-state operations use the strict overload above.
        /// </summary>
        internal static CampaignOperationBindingStatus TryCaptureSessionHeadBinding(
            SteamP2PManager transport, Operations.ActorOperationSessionBinding session,
            bool ignoreEndedLifetime, out CampaignOperationBinding binding)
        {
            binding = null;
            if (transport == null || session == null)
                return CampaignOperationBindingStatus.Refused;

            Registration observed;
            lock (Sync) observed = current;
            if (observed == null || observed.IsRetired ||
                !observed.IsBoundToSession(transport, session))
                return CampaignOperationBindingStatus.NoTypedCampaign;
            if (ignoreEndedLifetime &&
                !observed.IsLifetimePassiveCurrent(allowCompletedReceipt: true))
                return CampaignOperationBindingStatus.NoTypedCampaign;

            // A throw from the storage or native readers leaves the session typed
            // and unauthenticated, exactly like an unreadable head.
            CampaignRevisionReference admitted;
            try
            {
                if (!observed.TryReadOperationHead(out admitted, out string headError) ||
                    admitted == null)
                {
                    LastHeadReadRefusal = string.IsNullOrEmpty(headError)
                        ? "the campaign head could not be read" : headError;
                    return CampaignOperationBindingStatus.Refused;
                }
                if (!IsSessionBindingPassiveCurrent(observed, transport, session))
                {
                    LastHeadReadRefusal = "the campaign enrollment no longer matches the session";
                    return CampaignOperationBindingStatus.Refused;
                }
            }
            catch (Exception ex)
            {
                LastHeadReadRefusal = "the campaign head read failed: " + ex.Message;
                return CampaignOperationBindingStatus.Refused;
            }

            if (!CampaignOperationBinding.TryCreate(observed, admitted,
                    () => ReadSessionBindingHead(observed),
                    () => IsSessionBindingPassiveCurrent(observed, transport,
                        session),
                    out binding))
                return CampaignOperationBindingStatus.Refused;
            return CampaignOperationBindingStatus.Bound;
        }

        /// <summary>
        /// Returns the exact active enrollment identity for a session without reading the campaign head or opening a
        /// store. A null identity is a confirmed absence of a typed enrollment; false means the session or registration
        /// changed while the identity was observed. This is only a cheap rebind signal: data access still uses the
        /// head-reading capture above.
        /// </summary>
        internal static bool TryGetSessionEnrollmentIdentity(SteamP2PManager transport,
            Operations.ActorOperationSessionBinding session, out object identity)
        {
            identity = null;
            if (transport == null || session == null) return false;

            Registration observed;
            lock (Sync) observed = current;
            if (observed == null || observed.IsRetired) return true;

            try
            {
                if (!observed.IsBoundToSession(transport, session)) return true;
            }
            catch (Exception)
            {
                return false;
            }

            lock (Sync)
            {
                if (!ReferenceEquals(current, observed) || observed.IsRetired) return false;
                identity = observed.Incarnation;
                return true;
            }
        }

        private static CampaignRevisionReference ReadSessionBindingHead(
            Registration registration)
        {
            if (registration == null || registration.IsRetired)
                return null;
            if (!registration.TryReadOperationHead(out CampaignRevisionReference head,
                    out string headError))
            {
                LastHeadReadRefusal = string.IsNullOrEmpty(headError)
                    ? "the campaign head could not be read" : headError;
                return null;
            }
            lock (Sync)
            {
                if (!ReferenceEquals(current, registration) ||
                    registration.IsRetired)
                    return null;
            }
            return head;
        }

        // Callback-free: exact registration identity, exact transport and
        // session binding, and the enrollment's passive lifetime fence.
        private static bool IsSessionBindingPassiveCurrent(Registration registration,
            SteamP2PManager transport, Operations.ActorOperationSessionBinding session)
        {
            if (registration == null || registration.IsRetired ||
                !registration.IsBoundToSession(transport, session) ||
                !registration.IsLifetimePassiveCurrent(allowCompletedReceipt: true))
                return false;
            lock (Sync)
                return ReferenceEquals(current, registration) &&
                    !registration.IsRetired;
        }

        private static bool IsCurrentRegistration(Registration registration)
        {
            if (registration == null || registration.IsRetired) return false;
            Registration observed;
            lock (Sync) observed = current;
            if (!ReferenceEquals(observed, registration)) return false;

            if (!registration.IsLifetimeCurrent() ||
                !registration.IsLifetimePassiveCurrent(
                    allowCompletedReceipt: true))
            {
                RetireExact(registration);
                return false;
            }

            lock (Sync)
                return ReferenceEquals(current, registration) &&
                    !registration.IsRetired;
        }

        private static void RetireExact(Registration registration)
        {
            if (registration == null) return;
            bool retired = false;
            lock (Sync)
            {
                if (!ReferenceEquals(current, registration)) return;
                registration.MarkRetired();
                current = null;
                retired = true;
            }
            if (retired)
                registration.RetireOwnedStartupBinding();
        }
    }
}
