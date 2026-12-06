using System;

namespace GraveyardKeeperCoop.Multiplayer
{
    internal enum GameLogicsNativeCallDisposition : byte
    {
        Refuse,
        RunNative,
        RouteToHost
    }

    internal sealed class GameLogicsNativeCallAdmission
    {
        internal GameLogicsNativeCallDisposition Disposition { get; }
        internal object RouteContext { get; }

        internal GameLogicsNativeCallAdmission(
            GameLogicsNativeCallDisposition disposition, object routeContext = null)
        {
            Disposition = disposition;
            RouteContext = routeContext;
        }
    }

    /// <summary>
    /// Applies the disposition after callback-capable authentication has run.
    /// The session check here must be passive; the caller performs its
    /// established transport authority check once before this terminal bracket.
    /// </summary>
    internal static class GameLogicsNativeCallPolicy
    {
        internal static GameLogicsNativeCallDisposition Decide(
            bool onlineCoopEnabled,
            bool syncServiceAvailable,
            bool syncEnabled,
            bool host,
            Func<bool> targetIsCurrent,
            Func<bool> sessionIsCurrent)
        {
            if (!onlineCoopEnabled)
                return GameLogicsNativeCallDisposition.RunNative;

            if (!syncServiceAvailable || !IsCurrent(targetIsCurrent) ||
                !IsCurrent(sessionIsCurrent) ||
                !IsCurrent(targetIsCurrent))
                return GameLogicsNativeCallDisposition.Refuse;

            if (!syncEnabled || host)
                return GameLogicsNativeCallDisposition.RunNative;
            return GameLogicsNativeCallDisposition.RouteToHost;
        }

        internal static bool TryDispatch(Func<bool> admissionIsCurrent,
            Func<bool> prepare, Action dispatch)
        {
            if (!IsCurrent(admissionIsCurrent) || prepare == null ||
                dispatch == null || !prepare() ||
                !IsCurrent(admissionIsCurrent))
                return false;

            dispatch();
            return true;
        }

        private static bool IsCurrent(Func<bool> check)
        {
            if (check == null) return false;
            try { return check(); }
            catch (Exception) { return false; }
        }
    }
}
