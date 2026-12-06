namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Re-entrant scoped window that marks a remote-driven application as
    /// remote, so side effects the local game triggers while the window is
    /// open (spawned drops, dirtied field setters, repeat destruction notices)
    /// are recognised as echoes of replicated state instead of new local
    /// intent to put back on the network. Nesting is expected: an outer window
    /// may contain inner work that opens its own window, and the innermost
    /// owner leaving does not disarm the outer one.
    /// </summary>
    internal sealed class SuppressionWindow
    {
        private int depth;

        internal bool IsActive => depth > 0;

        internal void Enter()
        {
            depth++;
        }

        internal void Exit()
        {
            // An unmatched exit must clamp instead of wrapping the depth
            // negative; a negative depth would silently disarm every future
            // Enter until the imbalance was paid back.
            depth = depth > 0 ? depth - 1 : 0;
        }

        internal void Reset()
        {
            depth = 0;
        }
    }
}
