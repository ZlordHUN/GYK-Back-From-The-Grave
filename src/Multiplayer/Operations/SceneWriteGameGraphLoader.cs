namespace GraveyardKeeperCoop.Multiplayer.Operations
{
    /// <summary>
    /// The game-bound load for <see cref="SceneWriteNodeIndex"/>: the one place that names a game type for the node index. It
    /// loads a flow graph asset by name and runs nothing. Source pins (decompiled line numbers, checked against the copy):
    /// CustomFlowScript.GetGraph (Assembly-CSharp/CustomFlowScript.cs:54-62) asks SmartResourceHelper.GetResourceAs
    /// (Assembly-CSharp/SmartResourceHelper.cs:141-149) for "FlowCanvas/" + name, which the resource pool loads with
    /// Resources.Load (Assembly-CSharp/SmartResourceHelperPool.cs:15-31). Only the host reads graphs through this load.
    /// </summary>
    internal static class SceneWriteGameGraphLoader
    {
        /// <summary>Loads the named flow graph asset, or returns null when the game has none under that name.</summary>
        internal static object Load(string name)
        {
            return CustomFlowScript.GetGraph(name);
        }
    }
}
