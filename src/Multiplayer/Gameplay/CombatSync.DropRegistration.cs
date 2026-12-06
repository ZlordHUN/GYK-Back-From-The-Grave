using System.Collections.Generic;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class CombatSync
    {
        private static bool ContainsDropReference(
            List<DropResGameObject> drops,
            DropResGameObject expected)
        {
            if (drops == null || expected == null) return false;
            for (int i = 0; i < drops.Count; i++)
                if (ReferenceEquals(drops[i], expected)) return true;
            return false;
        }

        private void RegisterDrop(string netId, DropResGameObject drop)
        {
            if (!EnsureDropIdentityLifetimeCurrent())
                return;

            TryRegisterDropOnLifetime(netId, drop, dropIdentityLifetime, dropIdentityLease);
        }

        private bool TryRegisterDropOnLifetime(
            string netId,
            DropResGameObject drop,
            DropIdentityLifetimeState<DropResGameObject> lifetime,
            object lease,
            DropIdentityLifetimeScope expectedOperationScope = null)
        {
            if (lifetime == null || !lifetime.IsCurrentLease(this, lease) ||
                !TryCaptureDropIdentityScope(out DropIdentityLifetimeScope initialScope) ||
                (expectedOperationScope != null &&
                 !expectedOperationScope.MatchesOperationContext(initialScope)) ||
                !lifetime.IsCurrentScope(initialScope) || string.IsNullOrEmpty(netId) ||
                !IsUsableDrop(drop))
                return false;

            int instanceId = drop.GetInstanceID();
            Vector3 position = GetDropPosition(drop);
            if (!TryCaptureDropIdentityScope(out DropIdentityLifetimeScope currentScope) ||
                !initialScope.MatchesOperationContext(currentScope) ||
                (expectedOperationScope != null &&
                 !expectedOperationScope.MatchesOperationContext(currentScope)) ||
                !lifetime.IsCurrentScope(currentScope) ||
                !ReferenceEquals(dropIdentityLifetime, lifetime) ||
                !lifetime.IsCurrentLease(this, lease) ||
                !ReferenceEquals(CombatSync.Instance, this) ||
                !lifetime.TryRegisterDrop(
                    instanceId, netId, drop, this, lease, out _, out _))
                return false;
            lastDropPositions[instanceId] = position;
            return true;
        }

        private bool TryReplaceDestroyedDropOnLifetime(
            string netId,
            DropResGameObject expectedDestroyedDrop,
            DropResGameObject replacementDrop,
            DropIdentityLifetimeState<DropResGameObject> lifetime,
            object lease,
            DropIdentityLifetimeScope expectedOperationScope)
        {
            if (lifetime == null || ReferenceEquals(expectedDestroyedDrop, null) || replacementDrop == null ||
                IsUsableDrop(expectedDestroyedDrop) || !IsUsableDrop(replacementDrop) ||
                !lifetime.IsCurrentLease(this, lease) ||
                !TryCaptureDropIdentityScope(out DropIdentityLifetimeScope initialScope) ||
                !expectedOperationScope.MatchesOperationContext(initialScope) ||
                !lifetime.IsCurrentScope(initialScope) ||
                !lifetime.TryGetBindingIncludingDestroyed(netId, out DropResGameObject current, out _) ||
                !ReferenceEquals(current, expectedDestroyedDrop))
                return false;

            int instanceId = replacementDrop.GetInstanceID();
            Vector3 position = GetDropPosition(replacementDrop);
            if (!TryCaptureDropIdentityScope(out DropIdentityLifetimeScope currentScope) ||
                !initialScope.MatchesOperationContext(currentScope) ||
                !lifetime.IsCurrentScope(currentScope) ||
                !ReferenceEquals(dropIdentityLifetime, lifetime) ||
                !lifetime.IsCurrentLease(this, lease) ||
                !ReferenceEquals(CombatSync.Instance, this) ||
                !IsUsableDrop(replacementDrop) || IsUsableDrop(expectedDestroyedDrop) ||
                !lifetime.TryReplaceDestroyedBinding(instanceId, netId, expectedDestroyedDrop,
                    replacementDrop, this, lease, out _))
                return false;

            lastDropPositions[instanceId] = position;
            return true;
        }
    }
}
