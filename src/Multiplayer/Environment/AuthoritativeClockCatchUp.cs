using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    internal interface IClockCatchUpTarget
    {
        bool IsCurrent();
        bool IsStillBound();
        bool SameWorld(IClockCatchUpTarget other);
        int Day { get; set; }
        void ReplayDay();
        void SetTime(float timeK);
        void RefreshWeather();
        void RefreshHud();
        void ReportFailure(string message);
    }

    /// <summary>
    /// Bounded continuation of the existing client daily callback path. This
    /// is not a transaction/rollback facility for native daily side effects.
    /// </summary>
    internal enum DailyTransitionOutcome
    {
        /// <summary>The native end-of-day callback returned normally.</summary>
        Applied,
        /// <summary>The native callback threw; its effects may be partly run.</summary>
        Partial,
    }

    internal sealed class AuthoritativeClockCatchUp
    {
        internal const int MaxDaysPerTick = 4;
        internal const int MaxRequestAdmissionDepth = 4;
        // The most partial days the campaign records hold (CampaignRecords.MaximumPartialDays).
        internal const int MaxDurablePartialDays = 8;
        private sealed class RequestState
        {
            internal IClockCatchUpTarget Target;
            internal int Day, ExpectedDay;
            internal float Time;
            internal Action Completed;
            internal object Lifetime;
        }

        private RequestState active, deferredNormal;
        private IClockCatchUpTarget faultedWorld;
        private object lifetime = new object();
        private object requestAdmission = new object();
        private int requestAdmissionDepth;
        private bool ticking;
        // Days below this value have had their daily transition recorded in
        // this session. Forward catch-up never runs one of them again. -1 means
        // no session watermark yet; the first admitted request sets it to the
        // loaded day. Memory only: the durable record is later work.
        private int dailyWatermark = -1;
        private readonly Dictionary<int, DailyTransitionOutcome> dailyRecords =
            new Dictionary<int, DailyTransitionOutcome>();

        internal int DailyWatermark => dailyWatermark;

        // Member only (decision CE): called after the watermark moves, with the watermark and its partial days, or null
        // when more days ended partway than the records can hold. The machine-local member store writes it.
        internal Action<int, List<int>> DailyWatermarkMoved { get; set; }

        internal bool TryGetDailyTransition(int day, out DailyTransitionOutcome outcome) =>
            dailyRecords.TryGetValue(day, out outcome);

        internal static bool IsValid(int day, float timeK) => day >= 0 &&
            !float.IsNaN(timeK) && !float.IsInfinity(timeK) && timeK >= 0f && timeK <= 1f;

        internal bool Request(IClockCatchUpTarget target, int day, float timeK, Action completed = null)
        {
            if (target == null || !IsValid(day, timeK)) return false;
            object admission = new object();
            requestAdmission = admission;
            // Bound persistent request-from-identity-query recursion while
            // allowing a newer nested sample to supersede an unfinished one.
            if (requestAdmissionDepth >= MaxRequestAdmissionDepth) return false;
            requestAdmissionDepth++;
            object capturedLifetime = lifetime;
            var capturedActive = active;
            var capturedDeferred = deferredNormal;
            var capturedFault = faultedWorld;
            bool Current() => ReferenceEquals(requestAdmission, admission) &&
                ReferenceEquals(lifetime, capturedLifetime) && ReferenceEquals(active, capturedActive) &&
                ReferenceEquals(deferredNormal, capturedDeferred) && ReferenceEquals(faultedWorld, capturedFault);
            try
            {
                if (!target.IsStillBound() || !Current()) return false;
                int expectedDay = target.Day;
                if (expectedDay < 0 || !Current()) return false;
                if (capturedFault != null)
                {
                    bool sameFaultedWorld = target.SameWorld(capturedFault);
                    if (!Current() || sameFaultedWorld) return false;
                }
                bool defer = false;
                if (capturedActive?.Completed != null && completed == null)
                {
                    bool wakeBound = capturedActive.Target.IsStillBound();
                    if (!Current()) return false;
                    if (wakeBound)
                    {
                        defer = target.SameWorld(capturedActive.Target);
                        if (!Current()) return false;
                    }
                }
                // Native identity lookups above may receive a newer sample or
                // reset this application. Reject the older admission rather than
                // replacing newer deferred work or adopting a changed native day.
                if (!target.IsStillBound() || !Current() || target.Day != expectedDay || !Current()) return false;
                // The first admitted request of a session starts its watermark
                // at the loaded day. Earlier days are never replayed by it.
                if (dailyWatermark < 0) dailyWatermark = expectedDay;
                var next = new RequestState { Target = target, Day = day, Time = timeK,
                    ExpectedDay = expectedDay, Completed = completed, Lifetime = capturedLifetime };
                faultedWorld = null;
                if (defer)
                {
                    // A timestamped WakeAll must install its exact clock before
                    // wake/autosave. Later normal samples wait behind it.
                    deferredNormal = next;
                }
                else
                {
                    active = next;
                    deferredNormal = null;
                }
                return true;
            }
            catch (Exception) { return false; }
            finally { requestAdmissionDepth--; }
        }

        /// <summary>
        /// The durable form of the watermark: the watermark (zero when no day has been applied in this session)
        /// and the partial days below it, ascending. Returns false when more days ended partway than the records
        /// can hold; the caller must then refuse the checkpoint rather than drop a partial day.
        /// </summary>
        internal bool TryCopyDailyWatermark(out int watermark, List<int> partialDays)
        {
            watermark = dailyWatermark < 0 ? 0 : dailyWatermark;
            if (partialDays == null) return false;
            partialDays.Clear();
            foreach (KeyValuePair<int, DailyTransitionOutcome> record in dailyRecords)
                if (record.Value == DailyTransitionOutcome.Partial) partialDays.Add(record.Key);
            partialDays.Sort();
            return partialDays.Count <= MaxDurablePartialDays;
        }

        /// <summary>
        /// Restores a saved watermark into a session that has not admitted a request yet. The loaded days below
        /// the watermark are never applied again, and a partial day stays partial. Refuses, and changes nothing,
        /// unless the session is fresh (reset) and the partial days are ascending and below the watermark.
        /// </summary>
        internal bool TryRestoreDailyWatermark(int watermark, IReadOnlyList<int> partialDays)
        {
            if (watermark < 0 || partialDays == null || dailyWatermark != -1 || dailyRecords.Count != 0 ||
                active != null || deferredNormal != null || partialDays.Count > MaxDurablePartialDays) return false;
            int previous = -1;
            foreach (int day in partialDays)
            {
                if (day < 0 || day >= watermark || day <= previous) return false;
                previous = day;
            }
            if (watermark == 0) return partialDays.Count == 0;
            dailyWatermark = watermark;
            foreach (int day in partialDays) dailyRecords[day] = DailyTransitionOutcome.Partial;
            return true;
        }

        internal void Reset()
        {
            lifetime = new object();
            active = deferredNormal = null;
            faultedWorld = null;
            dailyWatermark = -1;
            dailyRecords.Clear();
        }

        internal void Tick()
        {
            if (ticking || active == null) return;
            ticking = true;
            var request = active;
            try
            {
                if (!Authorize(request)) return;
                int replayed = 0;
                while (request.ExpectedDay < request.Day && replayed < MaxDaysPerTick)
                {
                    if (!Authorize(request)) return;
                    int before = request.ExpectedDay;
                    if (before < dailyWatermark)
                    {
                        // This day's transition already ran in this session
                        // (for example before a backward debug clock). Move the
                        // clock through it without running any callback again.
                        int skipTo = Math.Min(dailyWatermark, request.Day);
                        try { request.Target.Day = skipTo; }
                        catch (Exception ex) { Fail(request, "Could not move the clock past applied days: " + ex.Message); return; }
                        request.ExpectedDay = skipTo;
                        continue;
                    }
                    try { request.Target.ReplayDay(); }
                    catch (Exception ex)
                    {
                        // The callback ran in part. Record it as partial and
                        // never run that day again in this session.
                        RecordDailyTransition(request, before, DailyTransitionOutcome.Partial);
                        Fail(request, "Native end-of-day replay failed: " + ex.Message);
                        return;
                    }
                    RecordDailyTransition(request, before, DailyTransitionOutcome.Applied);
                    // Native OnEndOfDay owns its single increment. Never add a
                    // fallback increment or rerun a partially executed callback.
                    if (!ReferenceEquals(active, request)) return;
                    if (!request.Target.IsStillBound()) { Retire(request); return; }
                    if (request.Target.Day != before + 1)
                    {
                        Fail(request, "Native end-of-day replay did not advance exactly one day.");
                        return;
                    }
                    request.ExpectedDay = before + 1;
                    replayed++;
                }
                if (request.ExpectedDay < request.Day || !Authorize(request)) return;
                // Backward corrections retain the previous behavior (no reverse
                // daily callbacks). Newer host sequence ordering remains outside
                // this application helper; day number is not a stream sequence.
                request.Target.Day = request.Day;
                request.ExpectedDay = request.Day;
                try { request.Target.SetTime(request.Time); }
                catch (Exception ex) { Fail(request, "Could not install the final clock: " + ex.Message); return; }
                if (!Authorize(request)) return;
                Refresh(request, request.Target.RefreshWeather, "weather");
                if (!Authorize(request)) return;
                Refresh(request, request.Target.RefreshHud, "HUD");
                if (!Authorize(request)) return;

                var completion = request.Completed;
                var following = deferredNormal;
                var completedLifetime = lifetime;
                active = deferredNormal = null; // consume before callback/reentry
                try { completion?.Invoke(); }
                catch (Exception ex) { Report(request.Target, "Clock completion callback failed: " + ex.Message); }
                if (active == null && ReferenceEquals(lifetime, completedLifetime) && following != null)
                {
                    object restoreAdmission = requestAdmission;
                    var restoreDeferred = deferredNormal;
                    bool CanRestore() => active == null && ReferenceEquals(deferredNormal, restoreDeferred) &&
                        ReferenceEquals(lifetime, completedLifetime) && ReferenceEquals(requestAdmission, restoreAdmission);
                    // The retained target may resolve native identity while a
                    // newer request is being delivered. Never overwrite that
                    // newly admitted work after returning from its callback.
                    if (!following.Target.IsStillBound() || !CanRestore()) return;
                    int followingDay = following.Target.Day;
                    if (!CanRestore()) return;
                    // The wake has advanced the day since this sample arrived.
                    following.ExpectedDay = followingDay;
                    active = following;
                }
            }
            catch (Exception ex) { Fail(request, "Clock catch-up failed: " + ex.Message); }
            finally { ticking = false; }
        }

        // Called after each native callback returns or throws. A callback from
        // an earlier lifetime (after Reset) must not write into the new session.
        private void RecordDailyTransition(RequestState request, int day, DailyTransitionOutcome outcome)
        {
            if (!ReferenceEquals(request.Lifetime, lifetime)) return;
            dailyRecords[day] = outcome;
            if (day + 1 > dailyWatermark) dailyWatermark = day + 1;
            NotifyDailyWatermarkMoved();
        }

        private void NotifyDailyWatermarkMoved()
        {
            Action<int, List<int>> moved = DailyWatermarkMoved;
            if (moved == null) return;
            var partial = new List<int>();
            moved(dailyWatermark, TryCopyDailyWatermark(out _, partial) ? partial : null);
        }

        private bool Authorize(RequestState request)
        {
            if (!Bound(request)) { Retire(request); return false; }
            bool current;
            try { current = request.Target.IsCurrent(); }
            catch (Exception) { current = false; }
            // A temporary identity lookup failure leaves bound work pending.
            if (!Bound(request)) { Retire(request); return false; }
            return current;
        }

        private bool Bound(RequestState request) => ReferenceEquals(active, request) &&
            request.Target.IsStillBound() && request.Target.Day == request.ExpectedDay;

        private void Retire(RequestState request)
        {
            if (!ReferenceEquals(active, request)) return;
            active = deferredNormal = null;
        }

        private void Fail(RequestState request, string reason)
        {
            if (!ReferenceEquals(request.Lifetime, lifetime)) return;
            // A nested newer request must not resume a half-run daily callback
            // in this same campaign. An unrelated replacement world is untouched.
            if (active != null && !active.Target.SameWorld(request.Target)) return;
            faultedWorld = request.Target;
            active = deferredNormal = null;
            Report(request.Target, reason + " Client clock catch-up stopped; rejoin to restore host state.");
        }

        private static void Refresh(RequestState request, Action refresh, string label)
        {
            try { refresh(); }
            catch (Exception ex) { Report(request.Target, "Final clock installed, but " + label + " refresh failed: " + ex.Message); }
        }

        private static void Report(IClockCatchUpTarget target, string message)
        {
            try { if (target.IsStillBound()) target.ReportFailure(message); }
            catch (Exception) { /* Diagnostics must not replay or complete work. */ }
        }
    }
}
