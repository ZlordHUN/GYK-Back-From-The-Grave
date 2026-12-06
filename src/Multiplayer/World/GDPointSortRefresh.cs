using System;
using System.Collections.Generic;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    // Native Flow_DisableGDPoint forces these sorters after enabling a point.
    // This helper only performs that presentation work; it does not activate
    // objects, acknowledge a network mutation, or retain work for a later retry.
    internal static class GDPointSortRefresh
    {
        internal const int MaxComponents = 4096;
        internal const int MaxAncestry = 64;

        internal static bool TryRefresh(GameObject root, Func<bool> isCurrent)
        {
            try
            {
                if (root == null || isCurrent == null) return false;
                var captured = new Capture { Root = root, RootTransform = root.transform, Current = isCurrent };
                if (!captured.IsScopeCurrent()) return false;

                // Keep Unity's include-inactive traversal and component order.
                // Unity allocates the result before we can enforce this cap.
                RoundAndSortComponent[] components = root.GetComponentsInChildren<RoundAndSortComponent>(true);
                if (!captured.IsScopeCurrent() || components == null || components.Length > MaxComponents) return false;
                captured.Entries = new Entry[components.Length];
                var unique = new HashSet<RoundAndSortComponent>();
                for (int i = 0; i < components.Length; i++)
                {
                    RoundAndSortComponent component = components[i];
                    if (component == null || !unique.Add(component)) return false;
                    GameObject owner = component.gameObject;
                    Transform transform = component.transform;
                    if (owner == null || transform == null || !ReferenceEquals(owner.transform, transform)) return false;
                    var path = new List<Transform>();
                    Transform cursor = transform;
                    while (cursor != null && path.Count < MaxAncestry)
                    {
                        path.Add(cursor);
                        if (ReferenceEquals(cursor, captured.RootTransform)) break;
                        cursor = cursor.parent;
                    }
                    if (path.Count == 0 || !ReferenceEquals(path[path.Count - 1], captured.RootTransform)) return false;
                    captured.Entries[i] = new Entry { Component = component, Owner = owner, Transform = transform, Path = path.ToArray() };
                }
                if (!captured.IsAllCurrent()) return false;

                foreach (Entry entry in captured.Entries)
                {
                    if (!captured.IsEntryCurrent(entry)) return false;
                    // Do not call Update/SetZ or change enabled flags. Native
                    // sorting intentionally changes position and cache fields,
                    // which therefore are not part of the frozen identity proof.
                    entry.Component.DoUpdateStuff(true);
                    if (!captured.IsEntryCurrent(entry)) return false;
                }

                if (!captured.IsScopeCurrent()) return false;
                RoundAndSortComponent[] final = root.GetComponentsInChildren<RoundAndSortComponent>(true);
                if (!captured.IsAllCurrent() || final == null || final.Length != captured.Entries.Length) return false;
                for (int i = 0; i < final.Length; i++)
                    if (!ReferenceEquals(final[i], captured.Entries[i].Component)) return false;
                return captured.IsScopeCurrent();
            }
            catch (Exception) { return false; }
        }

        private sealed class Capture
        {
            internal GameObject Root;
            internal Transform RootTransform;
            internal Func<bool> Current;
            internal Entry[] Entries;

            internal bool IsScopeCurrent()
            {
                // The caller supplies its original passive owner/session proof.
                // Evaluate it before the frozen Unity identities so a rejected
                // or superseding caller cannot authorize a later sort write.
                if (!Current() || Root == null || RootTransform == null ||
                    !ReferenceEquals(Root.transform, RootTransform)) return false;
                return Current();
            }

            internal bool IsEntryCurrent(Entry entry) =>
                IsScopeCurrent() && HasSameIdentity(entry) && IsScopeCurrent();

            internal bool IsAllCurrent()
            {
                if (!IsScopeCurrent()) return false;
                foreach (Entry entry in Entries)
                    if (!HasSameIdentity(entry)) return false;
                return IsScopeCurrent();
            }

            private static bool HasSameIdentity(Entry entry)
            {
                if (entry == null || entry.Component == null || entry.Owner == null || entry.Transform == null ||
                    !ReferenceEquals(entry.Component.gameObject, entry.Owner) ||
                    !ReferenceEquals(entry.Component.transform, entry.Transform) ||
                    !ReferenceEquals(entry.Owner.transform, entry.Transform)) return false;
                for (int i = 0; i < entry.Path.Length; i++)
                    if (entry.Path[i] == null || (i + 1 < entry.Path.Length &&
                        !ReferenceEquals(entry.Path[i].parent, entry.Path[i + 1]))) return false;
                return true;
            }
        }

        private sealed class Entry
        {
            internal RoundAndSortComponent Component;
            internal GameObject Owner;
            internal Transform Transform;
            internal Transform[] Path;
        }
    }
}
