using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Characters;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// Diagnostic logging for A* pathfinding failures. The game already logs
    /// "Failed pathfinding! [obj_id]" but not the intended destination or the
    /// WGO's current position — both of which are needed to diagnose scripted
    /// NPC movement breaking in multiplayer (e.g. the donkey failing to walk
    /// home because its destination is off-navmesh when networked).
    /// </summary>
    [HarmonyPatch(typeof(MovementComponent), "OnPathFailed")]
    public static class MovementPathFailureDiagnostic
    {
        private const float MaxCutsceneRecoveryDistance = 768f;
        private const float MaxBishopDepartureRecoveryDistance = 4096f;
        private static readonly FieldInfo MovementOnCompleteField =
            AccessTools.Field(typeof(MovementComponent), "on_complete");
        private static readonly MethodInfo ChangeMovementStateMethod =
            AccessTools.Method(
                typeof(MovementComponent),
                "ChangeMovementState",
                new[]
                {
                    typeof(MovementComponent.MovementState),
                    typeof(bool),
                    typeof(bool)
                });

        [HarmonyPrefix]
        public static bool Prefix(MovementComponent __instance)
        {
            try
            {
                var wgo = __instance?.wgo;
                if (wgo == null) return true;

                Vector2 dest = __instance.astar != null ? (Vector2)__instance.astar.destination : Vector2.zero;
                if (dest.sqrMagnitude < 0.0001f) return true;

                Vector2 pos = wgo.transform != null ? (Vector2)wgo.transform.position : Vector2.zero;
                float dist = Vector2.Distance(pos, dest);

                bool isDonkey = string.Equals(wgo.obj_id, "donkey", System.StringComparison.OrdinalIgnoreCase)
                                 || string.Equals(wgo.custom_tag, "donkey", System.StringComparison.OrdinalIgnoreCase);

                CoopMod.Logger.LogWarning(
                    $"[PathFail] {(isDonkey ? "DONKEY" : "WGO")} obj_id='{wgo.obj_id}' tag='{wgo.custom_tag}' " +
                    $"pos={pos} dest={dest} dist={dist:F1}" +
                    (isDonkey ? "  << donkey scripted movement failed (destination likely off-navmesh in MP)" : string.Empty));

                var onlineCoop = Network.OnlineCoopManager.Instance;
                CharacterActorContext donkeyActor = null;
                bool interactionOwned = false;
                bool isAuthoritativeDonkeyExit =
                    isDonkey &&
                    onlineCoop != null &&
                    onlineCoop.IsOnlineCoopEnabled &&
                    TryCaptureDonkeyDepartureAuthority(wgo, out donkeyActor,
                        out interactionOwned) &&
                    MovementOnCompleteField?.GetValue(__instance) != null &&
                    ChangeMovementStateMethod != null &&
                    dest.x - pos.x > 1000f &&
                    dest.x - pos.x < 16384f &&
                    Mathf.Abs(dest.y - pos.y) < 256f;

                if (isAuthoritativeDonkeyExit)
                {
                    // Keep the exact native completion callback: StopMovement()
                    // clears it and prevents the Flow_GoTo arrival from finishing.
                    ChangeMovementStateMethod.Invoke(__instance,
                        new object[] { MovementComponent.MovementState.None, false, false });
                    __instance.StopImmediate();
                    DonkeyExitRecovery recovery = wgo.GetComponent<DonkeyExitRecovery>();
                    if (recovery == null)
                    {
                        recovery = wgo.gameObject.AddComponent<DonkeyExitRecovery>();
                    }
                    recovery.Initialize(__instance, wgo, dest, donkeyActor, interactionOwned);
                    CoopMod.Logger.LogWarning("[PathFail] Replaced stalled donkey cemetery exit with exact-actor-authorized straight-line recovery");
                    return false;
                }

                bool isAuthoritativeBishopRepair =
                    !isDonkey &&
                    onlineCoop != null &&
                    onlineCoop.IsOnlineCoopEnabled &&
                    onlineCoop.IsHost &&
                    dist <= MaxBishopDepartureRecoveryDistance &&
                    MovementOnCompleteField?.GetValue(__instance) != null &&
                    BishopScheduleRepairPatches.IsRepairDepartureRoute(
                        __instance,
                        wgo,
                        dest);
                if (isAuthoritativeBishopRepair &&
                    TryBeginCutsceneRecovery(__instance, wgo, dest))
                {
                    CoopMod.Logger.LogWarning(
                        "[PathFail] Replaced stalled repair-owned Bishop " +
                        $"departure with bounded direct recovery to {dest}");
                    return false;
                }

                bool isAuthoritativeCutsceneActor =
                    !isDonkey &&
                    onlineCoop != null &&
                    onlineCoop.IsOnlineCoopEnabled &&
                    (CutsceneSyncPatches.IsAuthoritativeNpcAnimationWindowActive() ||
                     NpcInteractionSyncPatches.IsAuthoritativeNpcAnimationWindowActive()) &&
                    NpcVisualSync.Instance
                        ?.IsRegisteredLocalCutsceneActorForPathRecovery(wgo) == true &&
                    dist <= MaxCutsceneRecoveryDistance &&
                    MovementOnCompleteField?.GetValue(__instance) != null;
                if (isAuthoritativeCutsceneActor &&
                    TryBeginCutsceneRecovery(__instance, wgo, dest))
                {
                    CoopMod.Logger.LogWarning(
                        $"[PathFail] Replaced stalled cutscene route for " +
                        $"'{wgo.obj_id}' with bounded direct recovery to {dest}");
                    return false;
                }
            }
            catch { }

            return true;
        }

        internal static bool TryCaptureDonkeyDepartureAuthority(
            WorldGameObject donkey,
            out CharacterActorContext actor,
            out bool interactionOwned)
        {
            interactionOwned = NpcInteractionSyncPatches.TryCaptureLocalDonkeyDepartureActor(
                donkey, out actor);
            if (interactionOwned)
                return true;

            // Preserve recovery of ordinary host-owned Donkey schedules. A host
            // observing a client-owned story flow must not steal that departure.
            // A member's own scene also sends Donkey off after it has ended (the
            // Gerry body scene); with no other player driving him there, that
            // route is the member's own and gets the same recovery. Without it
            // he stood on the road for good (live 12-06).
            var online = Network.OnlineCoopManager.Instance;
            if (online == null || !online.IsOnlineCoopEnabled ||
                CutsceneSyncPatches.HasRemoteNpcVisualAuthority() ||
                NpcInteractionSyncPatches.HasRemoteNpcVisualAuthority() ||
                !SteamIdCharacterResolver.TryResolveCurrentLocalWorldObject(
                    out SteamIdCharacterHandle handle, out WorldGameObject _,
                    out CharacterHandleFailure _))
                return false;

            return SteamIdCharacterResolver.TryCaptureActorContext(handle, out actor,
                out CharacterHandleFailure _);
        }

        private static bool TryBeginCutsceneRecovery(
            MovementComponent movement,
            WorldGameObject wgo,
            Vector2 destination)
        {
            if (movement == null || wgo == null ||
                ChangeMovementStateMethod == null)
            {
                return false;
            }

            CutsceneNpcPathRecovery existing =
                wgo.GetComponent<CutsceneNpcPathRecovery>();
            if (existing?.IsActive == true)
                return true;

            try
            {
                // Stop the failed A* writer without clearing the completion callback
                // that advances Flow_GoTo's "Came to dest" output.
                ChangeMovementStateMethod.Invoke(
                    movement,
                    new object[]
                    {
                        MovementComponent.MovementState.None,
                        false,
                        false
                    });
                movement.StopImmediate();

                CutsceneNpcPathRecovery recovery =
                    existing ??
                    wgo.gameObject.AddComponent<CutsceneNpcPathRecovery>();
                recovery.Initialize(movement, wgo, destination);
                return recovery.IsActive;
            }
            catch (System.Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    $"[PathFail] Could not start cutscene route recovery for " +
                    $"'{wgo.obj_id}': {ex.Message}");
                return false;
            }
        }
    }

    /// <summary>
    /// A short, already-visible cutscene route may fail after dynamic grave/build
    /// navigation changes. Finish only that enrolled actor's remaining route and
    /// invoke the original MovementComponent completion path so the Flow graph can
    /// leave transient states such as bishop_on_way.
    /// </summary>
    internal sealed class CutsceneNpcPathRecovery : MonoBehaviour
    {
        private const float DefaultWalkSpeed = 1.2f * 96f;
        private const float MaximumRecoverySeconds = 8f;
        private static readonly MethodInfo MovementOnCompleteMethod =
            AccessTools.Method(typeof(MovementComponent), "OnComplete");

        private MovementComponent movement;
        private WorldGameObject actor;
        private Vector2 destination;
        private float walkSpeed;
        private float startedAt;

        internal bool IsActive { get; private set; }

        internal void Initialize(
            MovementComponent targetMovement,
            WorldGameObject targetActor,
            Vector2 targetDestination)
        {
            movement = targetMovement;
            actor = targetActor;
            destination = targetDestination;
            startedAt = Time.realtimeSinceStartup;
            float configuredSpeed =
                actor?.data?.GetParam("speed", 1.2f) ?? 1.2f;
            walkSpeed = configuredSpeed > 0f
                ? configuredSpeed * 96f
                : DefaultWalkSpeed;
            IsActive =
                movement != null &&
                actor != null &&
                MovementOnCompleteMethod != null;
        }

        internal void Cancel()
        {
            IsActive = false;
            Destroy(this);
        }

        private void Update()
        {
            if (!IsActive || movement == null || actor == null)
            {
                Destroy(this);
                return;
            }

            Network.OnlineCoopManager onlineCoop =
                Network.OnlineCoopManager.Instance;
            if (onlineCoop == null || !onlineCoop.IsOnlineCoopEnabled)
            {
                IsActive = false;
                Destroy(this);
                return;
            }

            Vector3 current = actor.transform.position;
            Vector2 current2 = new Vector2(current.x, current.y);
            Vector2 next = Vector2.MoveTowards(
                current2,
                destination,
                walkSpeed * Time.deltaTime);
            ApplyPosition(next, current.z);
            ApplyWalkingPresentation(destination - next);

            bool reached = (next - destination).sqrMagnitude < 1f;
            bool timedOut =
                Time.realtimeSinceStartup - startedAt >=
                MaximumRecoverySeconds;
            if (!reached && !timedOut)
                return;

            ApplyPosition(destination, current.z);
            movement.StopImmediate();
            BaseCharacterComponent character = actor.components?.character;
            character?.SetAnimationState(
                CharAnimState.Idle,
                ItemDefinition.ItemType.None);

            IsActive = false;
            try
            {
                MovementOnCompleteMethod.Invoke(movement, null);
                CoopMod.Logger.LogInfo(
                    $"[CutscenePathRecovery] Completed scripted route for " +
                    $"'{actor.obj_id}' at {destination}" +
                    (timedOut ? " after the recovery timeout" : ""));
            }
            catch (System.Exception ex)
            {
                CoopMod.Logger.LogError(
                    $"[CutscenePathRecovery] Failed to complete scripted route " +
                    $"for '{actor.obj_id}': {ex.Message}");
                movement.StopMovement();
            }
            Destroy(this);
        }

        private void ApplyPosition(Vector2 position, float z)
        {
            Vector3 worldPosition =
                new Vector3(position.x, position.y, z);
            actor.transform.position = worldPosition;
            BaseCharacterComponent character = actor.components?.character;
            if (character?.body != null)
            {
                character.body.position = position;
                character.body.velocity = Vector2.zero;
                character.body.angularVelocity = 0f;
            }
            actor.RefreshPositionCache();
            actor.round_and_sort?.MarkPositionDirty();
        }

        private void ApplyWalkingPresentation(Vector2 remaining)
        {
            BaseCharacterComponent character = actor.components?.character;
            if (character == null)
                return;

            if (remaining.sqrMagnitude > 0.01f)
            {
                Direction direction;
                if (Mathf.Abs(remaining.x) >= Mathf.Abs(remaining.y))
                    direction = remaining.x >= 0f ? Direction.Right : Direction.Left;
                else
                    direction = remaining.y >= 0f ? Direction.Up : Direction.Down;
                character.LookAt(direction);
            }
            if (character.anim_state != CharAnimState.Walking)
            {
                character.SetAnimationState(
                    CharAnimState.Walking,
                    ItemDefinition.ItemType.None);
            }
        }
    }

    /// <summary>
    /// The donkey's first cemetery exit targets an off-screen point far outside the
    /// local A* route. If that vanilla route stalls in online co-op, preserve the
    /// visible walk-off and then place the donkey at the intended destination.
    /// </summary>
    internal sealed class DonkeyExitRecovery : MonoBehaviour
    {
        private const float WalkSpeed = 1.2f * 96f;
        private const float VisibleWalkSeconds = 12f;

        private WorldGameObject donkey;
        private Vector2 destination;
        private float startedAt;
        private bool initialized;
        private MovementComponent movement;
        private CharacterActorContext ownerActor;
        private object nativeCompletion;
        private bool interactionOwned;
        private static readonly FieldInfo MovementOnCompleteField =
            AccessTools.Field(typeof(MovementComponent), "on_complete");
        private static readonly MethodInfo MovementOnCompleteMethod =
            AccessTools.Method(typeof(MovementComponent), "OnComplete");

        internal bool IsActive => initialized;

        public void Initialize(MovementComponent targetMovement, WorldGameObject targetDonkey,
            Vector2 targetDestination, CharacterActorContext actor, bool ownsInteraction)
        {
            movement = targetMovement;
            ownerActor = actor;
            interactionOwned = ownsInteraction;
            nativeCompletion = MovementOnCompleteField?.GetValue(movement);
            donkey = targetDonkey;
            destination = targetDestination;
            startedAt = Time.realtimeSinceStartup;
            initialized = donkey != null && movement != null && ownerActor != null &&
                nativeCompletion != null && MovementOnCompleteMethod != null;
            if (!initialized)
                return;

            BaseCharacterComponent character = donkey?.components?.character;
            if (character != null)
            {
                if (character.body != null)
                {
                    character.body.simulated = true;
                    character.body.bodyType = RigidbodyType2D.Kinematic;
                }
                character.LookAt(Direction.Right);
                character.SetAnimationState(CharAnimState.Walking, ItemDefinition.ItemType.None);
            }
            HideDroppedCorpseFromCart();
        }

        private void Update()
        {
            if (!initialized || donkey == null)
            {
                Destroy(this);
                return;
            }

            var onlineCoop = Network.OnlineCoopManager.Instance;
            if (onlineCoop == null || !onlineCoop.IsOnlineCoopEnabled ||
                !MovementPathFailureDiagnostic.TryCaptureDonkeyDepartureAuthority(
                    donkey, out CharacterActorContext currentActor, out bool currentInteractionOwned) ||
                interactionOwned != currentInteractionOwned ||
                (interactionOwned && !object.ReferenceEquals(ownerActor, currentActor)) ||
                ownerActor.SteamId != currentActor.SteamId ||
                !object.ReferenceEquals(MovementOnCompleteField?.GetValue(movement), nativeCompletion) ||
                !ownerActor.TryEnter(out CharacterActorScope scope, out CharacterHandleFailure _))
            {
                initialized = false;
                Destroy(this);
                return;
            }

            using (scope)
            {
                Vector3 current = donkey.transform.position;
                Vector2 next2 = Vector2.MoveTowards(
                    new Vector2(current.x, current.y),
                    destination,
                    WalkSpeed * Time.deltaTime);
                Vector3 next = new Vector3(next2.x, next2.y, current.z);

                donkey.transform.position = next;
                BaseCharacterComponent character = donkey.components?.character;
                if (character != null)
                {
                    if (character.body != null)
                    {
                        character.body.position = next2;
                        character.body.velocity = Vector2.zero;
                        character.body.angularVelocity = 0f;
                    }
                    character.LookAt(Direction.Right);
                    if (character.anim_state != CharAnimState.Walking)
                    {
                        character.SetAnimationState(CharAnimState.Walking, ItemDefinition.ItemType.None);
                    }
                }
                HideDroppedCorpseFromCart();
                donkey.RefreshPositionCache();
                donkey.round_and_sort?.MarkPositionDirty();

                bool visibleWalkFinished = Time.realtimeSinceStartup - startedAt >= VisibleWalkSeconds;
                bool reachedDestination = (next2 - destination).sqrMagnitude < 1f;
                if (!visibleWalkFinished && !reachedDestination)
                {
                    return;
                }

                Vector3 final = new Vector3(destination.x, destination.y, next.z);
                donkey.transform.position = final;
                if (character?.body != null)
                {
                    character.body.position = destination;
                }
                donkey.RefreshPositionCache();

                ChunkedGameObject chunk = donkey.GetComponent<ChunkedGameObject>();
                if (chunk != null)
                {
                    chunk.active_now_because_of_movement = false;
                    chunk.RecalculateChunk();
                }

                CoopMod.Logger.LogInfo($"[DonkeyExit] Walk-off recovery completed at {destination}");
                initialized = false;
                try
                {
                    // Native OnComplete clears the callback before invoking it and
                    // publishes the GD-point arrival under the original local actor.
                    // A client-owned first Donkey flow is never substituted by host.
                    movement.StopImmediate();
                    character?.SetAnimationState(CharAnimState.Idle, ItemDefinition.ItemType.None);
                    MovementOnCompleteMethod.Invoke(movement, null);
                }
                catch (System.Exception ex)
                {
                    CoopMod.Logger.LogWarning("[DonkeyExit] Native departure completion failed: " + ex.Message);
                }
                Destroy(this);
            }
        }

        private void LateUpdate()
        {
            if (initialized)
            {
                HideDroppedCorpseFromCart();
            }
        }

        private void HideDroppedCorpseFromCart()
        {
            DonkeyCartCorpseVisualGuard.HideCartCorpseVisuals(donkey);
        }
    }

    /// <summary>
    /// The donkey prefab has direction/animation-specific corpse renderers. Vanilla
    /// hides the active renderer when the body is dropped, but changing to the exit
    /// walk animation can enable another corpse renderer. Latch the first drop and
    /// keep every cart corpse renderer hidden for the remainder of that departure.
    /// </summary>
    internal sealed class DonkeyCartCorpseVisualGuard : MonoBehaviour
    {
        private const float ExitMovementThreshold = 4f;
        private const float NearbyCorpseRendererRadius = 512f;
        private const float CleanupAfterDropSeconds = 30f;
        private const float MaximumLifetimeSeconds = 300f;

        private WorldGameObject donkey;
        private float initialX;
        private float startedAt;
        private float dropObservedAt;
        private float nextNearbyRendererScanAt;
        private bool dropObserved;
        private bool loggedPostSkinMatch;
        private readonly List<SpriteRenderer> trackedCorpseRenderers =
            new List<SpriteRenderer>();

        internal bool CorpseDetached => dropObserved;

        internal static bool IsDonkey(WorldGameObject candidate)
        {
            return candidate != null &&
                   (string.Equals(
                        candidate.obj_id,
                        "donkey",
                        System.StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(
                        candidate.custom_tag,
                        "donkey",
                        System.StringComparison.OrdinalIgnoreCase));
        }

        internal static bool IsCorpseDetached(WorldGameObject targetDonkey)
        {
            return targetDonkey != null &&
                   targetDonkey
                       .GetComponent<DonkeyCartCorpseVisualGuard>()
                       ?.CorpseDetached == true;
        }

        public static void Ensure(WorldGameObject targetDonkey)
        {
            if (targetDonkey == null)
            {
                return;
            }

            DonkeyCartCorpseVisualGuard guard =
                targetDonkey.GetComponent<DonkeyCartCorpseVisualGuard>();
            if (guard == null)
            {
                guard = targetDonkey.gameObject.AddComponent<DonkeyCartCorpseVisualGuard>();
                guard.Initialize(targetDonkey);
            }
            else if (!guard.dropObserved)
            {
                guard.Initialize(targetDonkey);
            }
        }

        internal static DonkeyCartCorpseVisualGuard MarkCorpseDropped(
            WorldGameObject targetDonkey,
            string source)
        {
            if (!IsDonkey(targetDonkey))
                return null;

            DonkeyCartCorpseVisualGuard guard =
                targetDonkey.GetComponent<DonkeyCartCorpseVisualGuard>();
            if (guard == null)
            {
                guard =
                    targetDonkey.gameObject
                        .AddComponent<DonkeyCartCorpseVisualGuard>();
                guard.Initialize(targetDonkey);
            }
            else if (guard.donkey != targetDonkey)
            {
                guard.Initialize(targetDonkey);
            }

            guard.LatchCorpseDrop(source);
            return guard;
        }

        private void Initialize(WorldGameObject targetDonkey)
        {
            donkey = targetDonkey;
            initialX = donkey.transform.position.x;
            startedAt = Time.realtimeSinceStartup;
            dropObservedAt = 0f;
            nextNearbyRendererScanAt = 0f;
            dropObserved = false;
            loggedPostSkinMatch = false;
            trackedCorpseRenderers.Clear();
        }

        internal void EnforceAfterWgoVisualUpdate()
        {
            EnforceCorpseDetachedVisual();
        }

        internal void EnforceCorpseDetachedVisual()
        {
            if (!dropObserved || donkey == null)
                return;

            int reappliedNetworkRenderers =
                NpcVisualSync.Instance
                    ?.ReapplyLatestAuthoritativeVisual(donkey) ?? 0;
            int matchedObjects = HideCartCorpseVisuals(
                donkey,
                trackedCorpseRenderers);
            if ((reappliedNetworkRenderers > 0 || matchedObjects > 0) &&
                !loggedPostSkinMatch)
            {
                loggedPostSkinMatch = true;
                CoopMod.Logger.LogInfo(
                    $"[DonkeyCart] Reasserted corpse-free authoritative cart visual " +
                    $"after local skin update; network_renderers={reappliedNetworkRenderers}, " +
                    $"fallback_matches={matchedObjects}");
            }
        }

        private void LateUpdate()
        {
            if (donkey == null)
            {
                Destroy(this);
                return;
            }

            float now = Time.realtimeSinceStartup;
            if (now - startedAt > MaximumLifetimeSeconds ||
                (dropObserved && now - dropObservedAt > CleanupAfterDropSeconds))
            {
                Destroy(this);
                return;
            }

            TrackCartCorpseRenderers();

            bool donkeyStartedExit =
                donkey.transform.position.x > initialX + ExitMovementThreshold;
            if (!dropObserved && donkeyStartedExit)
            {
                LatchCorpseDrop("departure movement fallback");
                NpcVisualSync.Instance?.BroadcastAuthoritativeStateNow(
                    donkey,
                    reliable: true);
            }

            if (dropObserved)
            {
                if (trackedCorpseRenderers.Count == 0 &&
                    now >= nextNearbyRendererScanAt)
                {
                    TrackNearbyCartCorpseRenderers();
                }
                HideCartCorpseVisuals(donkey, trackedCorpseRenderers);
            }
        }

        private void LatchCorpseDrop(string source)
        {
            if (dropObserved || donkey == null)
                return;

            dropObserved = true;
            dropObservedAt = Time.realtimeSinceStartup;
            TrackCartCorpseRenderers();
            TrackNearbyCartCorpseRenderers();
            int matchedObjects = HideCartCorpseVisuals(
                donkey,
                trackedCorpseRenderers);
            CoopMod.Logger.LogInfo(
                $"[DonkeyCart] Latched dropped corpse visual ({source}); " +
                $"matched_objects={matchedObjects}, " +
                $"tracked_renderers={trackedCorpseRenderers.Count}");
        }

        private void TrackCartCorpseRenderers()
        {
            SpriteRenderer[] renderers =
                donkey.GetComponentsInChildren<SpriteRenderer>(true);
            for (int i = 0; i < renderers.Length; i++)
            {
                SpriteRenderer renderer = renderers[i];
                if (renderer != null &&
                    IsExplicitCartCorpseSprite(renderer.sprite?.name) &&
                    !trackedCorpseRenderers.Contains(renderer))
                {
                    trackedCorpseRenderers.Add(renderer);
                }
            }
        }

        private void TrackNearbyCartCorpseRenderers()
        {
            nextNearbyRendererScanAt = Time.realtimeSinceStartup + 0.5f;
            SpriteRenderer[] renderers =
                UnityEngine.Object.FindObjectsOfType<SpriteRenderer>();
            Vector3 donkeyPosition = donkey.transform.position;
            float maxDistanceSqr =
                NearbyCorpseRendererRadius * NearbyCorpseRendererRadius;

            for (int i = 0; i < renderers.Length; i++)
            {
                SpriteRenderer renderer = renderers[i];
                if (renderer == null ||
                    !IsExplicitCartCorpseSprite(renderer.sprite?.name) ||
                    (renderer.transform.position - donkeyPosition).sqrMagnitude >
                    maxDistanceSqr ||
                    trackedCorpseRenderers.Contains(renderer))
                {
                    continue;
                }

                trackedCorpseRenderers.Add(renderer);
            }
        }

        internal static int HideCartCorpseVisuals(
            WorldGameObject targetDonkey,
            List<SpriteRenderer> trackedRenderers = null)
        {
            if (targetDonkey == null)
                return 0;

            int matchedObjects = 0;
            Transform donkeyRoot = targetDonkey.transform;
            Transform[] transforms =
                targetDonkey.GetComponentsInChildren<Transform>(true);
            for (int i = 0; i < transforms.Length; i++)
            {
                Transform transform = transforms[i];
                if (transform != donkeyRoot &&
                    IsCartCorpseObject(transform, donkeyRoot))
                {
                    transform.gameObject.SetActive(false);
                    matchedObjects++;
                }
            }

            // The departure corpse can be either a detachable child or baked
            // into the Corpse_express animation set. Replace baked frames with
            // their corpse-free donkey equivalents every LateUpdate so the
            // animator cannot restore the cart corpse.
            SpriteRenderer[] renderers =
                targetDonkey.GetComponentsInChildren<SpriteRenderer>(true);
            for (int i = 0; i < renderers.Length; i++)
            {
                SpriteRenderer renderer = renderers[i];
                if (TryReplaceCorpseExpressSprite(renderer))
                {
                    matchedObjects++;
                    continue;
                }

                if (renderer != null &&
                    (IsCartCorpseObject(renderer.transform, donkeyRoot) ||
                     IsExplicitCartCorpseSprite(renderer.sprite?.name)))
                {
                    renderer.enabled = false;
                    matchedObjects++;
                }
            }

            if (trackedRenderers != null)
            {
                for (int i = 0; i < trackedRenderers.Count; i++)
                {
                    SpriteRenderer renderer = trackedRenderers[i];
                    if (renderer != null)
                    {
                        renderer.enabled = false;
                    }
                }
            }

            return matchedObjects;
        }

        private static bool TryReplaceCorpseExpressSprite(
            SpriteRenderer renderer)
        {
            string spriteName = renderer?.sprite?.name;
            if (string.IsNullOrEmpty(spriteName))
                return false;

            string replacementName = null;
            if (spriteName.StartsWith(
                    "Corpse_express_body_walk_",
                    System.StringComparison.OrdinalIgnoreCase))
            {
                replacementName =
                    "donkey_body_walk_" +
                    spriteName.Substring(
                        "Corpse_express_body_walk_".Length);
            }
            else if (spriteName.StartsWith(
                         "Corpse_express_head_walk_",
                         System.StringComparison.OrdinalIgnoreCase))
            {
                replacementName =
                    "donkey_head_walk_" +
                    spriteName.Substring(
                        "Corpse_express_head_walk_".Length);
            }
            else if (spriteName.StartsWith(
                         "Corpse_express_trolley_",
                         System.StringComparison.OrdinalIgnoreCase))
            {
                replacementName =
                    "donkey_trolley_" +
                    spriteName.Substring(
                        "Corpse_express_trolley_".Length);
            }

            if (string.IsNullOrEmpty(replacementName))
                return false;

            Sprite replacement =
                EasySpritesCollection.GetSprite(
                    replacementName,
                    false,
                    string.Empty);
            if (replacement == null)
                return false;

            renderer.sprite = replacement;
            return true;
        }

        private static bool IsExplicitCartCorpseSprite(string spriteName)
        {
            return !string.IsNullOrEmpty(spriteName) &&
                   spriteName.IndexOf(
                       "corpse_express_corpse",
                       System.StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool IsCartCorpseObject(
            Transform transform,
            Transform donkeyRoot)
        {
            for (Transform current = transform;
                 current != null && current != donkeyRoot;
                 current = current.parent)
            {
                if (current.name.IndexOf(
                        "corpse_express_corpse",
                        System.StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>
    /// Flow_DropBody ultimately calls WorldGameObject.DropItem. Latch the cart's
    /// corpse-free state at that semantic transition instead of inferring it later
    /// from donkey movement, then publish it immediately from the current visual
    /// authority so out-of-scope observers cannot show a loaded-cart frame again.
    /// </summary>
    [HarmonyPatch(
        typeof(WorldGameObject),
        nameof(WorldGameObject.DropItem),
        new[]
        {
            typeof(Item),
            typeof(Direction),
            typeof(Vector3),
            typeof(float),
            typeof(bool)
        })]
    internal static class DonkeyBodyDropVisualPatch
    {
        [HarmonyPrefix]
        private static void Prefix(WorldGameObject __instance, Item item)
        {
            if (!IsBody(item))
            {
                return;
            }

            WorldGameObject donkey = __instance;
            if (!DonkeyCartCorpseVisualGuard.IsDonkey(donkey) &&
                !NpcInteractionSyncPatches.TryGetLocalDonkeyVisualActor(
                    out donkey))
            {
                return;
            }

            bool wasDetached =
                DonkeyCartCorpseVisualGuard.IsCorpseDetached(donkey);
            DonkeyCartCorpseVisualGuard.MarkCorpseDropped(
                donkey,
                "body drop");
            if (!wasDetached)
            {
                NpcVisualSync.Instance?.BroadcastAuthoritativeStateNow(
                    donkey,
                    reliable: true);
            }
        }

        private static bool IsBody(Item item)
        {
            if (item == null)
                return false;

            try
            {
                return item.id == "body" ||
                       item.definition?.type ==
                           ItemDefinition.ItemType.Body;
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>
    /// WorldGameObject.CustomLateUpdate runs component LateUpdate and then
    /// SkinChanger.CustomLateUpdate. Enforce the host's corpse-free donkey visual
    /// after that entire pipeline; an earlier BaseCharacterComponent hook is
    /// overwritten later in the same frame by the WGO skin changer.
    /// </summary>
    [HarmonyPatch(typeof(WorldGameObject), nameof(WorldGameObject.CustomLateUpdate))]
    internal static class DonkeyCartPostSkinVisualPatch
    {
        [HarmonyPostfix]
        private static void Postfix(WorldGameObject __instance)
        {
            if (__instance == null ||
                (__instance.obj_id != "donkey" &&
                 __instance.custom_tag != "donkey"))
            {
                return;
            }

            __instance.GetComponent<DonkeyCartCorpseVisualGuard>()
                ?.EnforceAfterWgoVisualUpdate();
        }
    }
}
