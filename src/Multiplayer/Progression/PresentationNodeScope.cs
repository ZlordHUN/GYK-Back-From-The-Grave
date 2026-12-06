using System;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Tells whether a native call was made by one Flow node, from the callback
    /// the node handed to it.
    ///
    /// A native method that other game code also calls cannot be hooked for a
    /// node on the open presentation alone: it would send the pause menu's,
    /// the world's and the mod's own calls as well. When the node passes a
    /// lambda as the call's callback, the lambda's closure class is nested in
    /// the node's class, and no other caller can hand over that closure. So
    /// the callback tells the node's call from every other caller's, including
    /// a call with no callback and a callback the mod wrapped.
    ///
    /// The node is named by its full type name, not by its type: a patch file
    /// that names a Flow node class by type is a patch on that node, which the
    /// script effect catalog reviews, and this check patches no node.
    /// </summary>
    public static class PresentationNodeScope
    {
        /// <summary>
        /// True when <paramref name="callback"/> is a single-target delegate
        /// whose method is declared by the type named
        /// <paramref name="nodeTypeFullName"/> or by a type nested in it, at any
        /// depth: the closure classes and the cached lambda class the compiler
        /// generates for the node's lambdas. The name is the type's full name,
        /// compared exactly. False for no callback, no node name, a delegate
        /// that combines several targets, and a method declared anywhere else.
        /// </summary>
        public static bool IsCreatedBy(Delegate callback, string nodeTypeFullName)
        {
            if (callback == null || string.IsNullOrEmpty(nodeTypeFullName) ||
                callback.GetInvocationList().Length != 1)
            {
                return false;
            }

            for (Type declaring = callback.Method.DeclaringType; declaring != null; declaring = declaring.DeclaringType)
            {
                if (string.Equals(declaring.FullName, nodeTypeFullName, StringComparison.Ordinal))
                    return true;
            }

            return false;
        }
    }
}
