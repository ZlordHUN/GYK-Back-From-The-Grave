using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Product only. A felled tree falls for every player.
    ///
    /// The game plays a tree's fall (its DisappearAnimation: the crown's falling
    /// parts and the "tree_fall" sound) only in the game whose player felled it,
    /// and swaps in the stump when the fall ends. Every other game receives the
    /// swap as a finished object, so the tree turned into a stump there with no
    /// fall (live 12-06). Just before such a swap is installed here, this takes a
    /// visual-only copy of the tree's falling parts and plays the game's own fall
    /// on it; the copy is removed when the fall ends. The swap itself is not
    /// delayed. The copy holds no world object, collider, animator or other game
    /// logic: everything but its sprites and the fall is stripped while it is
    /// still inactive, so nothing of it ever starts.
    ///
    /// Only a felling counts: the new object must be what the old one becomes at
    /// zero HP, and a fall this game is already playing is left alone.
    /// </summary>
    internal static class RemoteFallPresentation
    {
        // Fallback removal, should a part never report its end.
        private const float RemoveCopyAfterSeconds = 8f;

        private static readonly FieldInfo AfterZeroIdField =
            AccessTools.Field(typeof(ChancedStringValue), "_id");
        private static readonly FieldInfo AfterZeroSecondIdField =
            AccessTools.Field(typeof(ChancedStringValue), "_id2");

        private static GameObject inactiveHolder;
        private static bool failed;

        /// <summary>
        /// Starts the fall of <paramref name="felled"/> on a copy, when it is
        /// being replaced by what it becomes at zero HP. Returns the copy, or
        /// null when nothing was started. Call before the replacement is
        /// installed; pass the copy to <see cref="Discard"/> if the replacement
        /// is then refused.
        /// </summary>
        internal static GameObject TryStart(WorldGameObject felled, string newObjId)
        {
            if (failed || felled == null || string.IsNullOrEmpty(newObjId))
                return null;
            try
            {
                if (felled.is_removed || felled.playing_disappearing_anim ||
                    !felled.gameObject.activeInHierarchy ||
                    string.Equals(felled.obj_id, newObjId, StringComparison.Ordinal) ||
                    !BecomesAtZeroHp(felled, newObjId))
                    return null;

                DisappearAnimation fall = felled.GetComponentInChildren<DisappearAnimation>();
                if (fall == null || fall.GetType() == typeof(DisappearAnimation) ||
                    fall.GetComponentsInChildren<FallingPart>().Length == 0)
                    return null;

                Transform worldRoot = MainGame.me?.world_root;
                if (worldRoot == null)
                    return null;
                if (inactiveHolder == null)
                {
                    inactiveHolder = new GameObject("GYKCoop_RemoteFallCopies");
                    inactiveHolder.SetActive(false);
                }

                Transform source = fall.transform;
                // Under an inactive parent, none of the copy's components wake up.
                GameObject copy = UnityEngine.Object.Instantiate(source.gameObject, inactiveHolder.transform);
                copy.name = "GYKCoop_Fall_" + felled.obj_id;
                try { Strip(copy); }
                catch (Exception)
                {
                    UnityEngine.Object.Destroy(copy);
                    throw;
                }
                copy.transform.SetParent(worldRoot, false);
                copy.transform.position = source.position;
                copy.transform.rotation = source.rotation;
                copy.transform.localScale = DivideScale(source.lossyScale, worldRoot.lossyScale);

                DisappearAnimation copyFall = copy.GetComponent<DisappearAnimation>();
                if (copyFall == null)
                {
                    UnityEngine.Object.Destroy(copy);
                    return null;
                }
                GameObject toRemove = copy;
                copyFall.StartAnimation(() =>
                {
                    if (toRemove != null)
                        UnityEngine.Object.Destroy(toRemove);
                });
                UnityEngine.Object.Destroy(copy, RemoveCopyAfterSeconds);
                return copy;
            }
            catch (Exception ex)
            {
                failed = true;
                CoopMod.Logger.LogWarning("[RemoteFall] Turned off after an error: " + ex.Message);
                return null;
            }
        }

        /// <summary>Removes a copy whose replacement was refused.</summary>
        internal static void Discard(GameObject copy)
        {
            if (copy != null)
                UnityEngine.Object.Destroy(copy);
        }

        private static bool BecomesAtZeroHp(WorldGameObject felled, string newObjId)
        {
            ChancedStringValue after = felled.obj_def?.after_hp_0;
            if (after == null || AfterZeroIdField == null)
                return false;
            // The stored ids are read, not GetValue: that draws from the game's
            // random numbers for a chanced result.
            return string.Equals(AfterZeroIdField.GetValue(after) as string, newObjId, StringComparison.Ordinal) ||
                (AfterZeroSecondIdField != null &&
                 string.Equals(AfterZeroSecondIdField.GetValue(after) as string, newObjId, StringComparison.Ordinal));
        }

        // Keeps the sprites and the fall; everything else goes before the copy
        // is ever active. Behaviours go first, as other components may require
        // the rest.
        private static void Strip(GameObject copy)
        {
            var later = new List<Component>();
            foreach (Component component in copy.GetComponentsInChildren<Component>(true))
            {
                if (component == null || component is Transform || component is SpriteRenderer ||
                    component is FallingPart || component is DisappearAnimation)
                    continue;
                if (component is MonoBehaviour)
                    UnityEngine.Object.DestroyImmediate(component);
                else
                    later.Add(component);
            }
            // A component another one depends on is refused until that one is
            // gone, so passes repeat while any removal succeeds.
            for (int pass = 0; pass < 4; pass++)
            {
                bool removedAny = false;
                for (int i = 0; i < later.Count; i++)
                {
                    if (later[i] == null)
                        continue;
                    UnityEngine.Object.DestroyImmediate(later[i]);
                    if (later[i] == null)
                        removedAny = true;
                }
                if (!removedAny)
                    break;
            }
            for (int i = 0; i < later.Count; i++)
            {
                if (later[i] != null)
                    throw new InvalidOperationException("a component of the copy could not be removed: " +
                        later[i].GetType().Name);
            }
        }

        private static Vector3 DivideScale(Vector3 world, Vector3 parent) =>
            new Vector3(
                parent.x == 0f ? world.x : world.x / parent.x,
                parent.y == 0f ? world.y : world.y / parent.y,
                parent.z == 0f ? world.z : world.z / parent.z);
    }
}
