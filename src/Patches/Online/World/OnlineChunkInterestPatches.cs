using System;
using System.Collections.Generic;
using System.Threading;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Network;
using HarmonyLib;
using UnityEngine;

namespace GraveyardKeeperCoop.Patches
{
    [HarmonyPatch(typeof(ChunkManager))]
    internal static class OnlineChunkInterestPatches
    {
        private static OnlineChunkInterestSnapshot published = OnlineChunkInterestSnapshot.Empty;
        private static OnlineChunkInterestSnapshot completed = OnlineChunkInterestSnapshot.Empty;
        private static int remoteResultsMayBeQueued;
        [ThreadStatic] private static OnlineChunkInterestSnapshot workerPass;
        [ThreadStatic] private static VisibilityBatch visibilityBatch;

        internal sealed class VisibilityBatch
        {
            internal readonly OnlineChunkInterestCapture Remote;
            private readonly int x, y, radiusX, radiusY;
            private readonly MainGame game;
            private readonly GameSave save;
            private readonly Transform worldRoot;

            internal VisibilityBatch(MainGame game, GameSave save, Transform worldRoot,
                Vector3 camera, int radiusX, int radiusY, OnlineChunkInterestCapture remote)
            {
                this.game = game;
                this.save = save;
                this.worldRoot = worldRoot;
                x = Mathf.RoundToInt(camera.x / 96f);
                y = Mathf.RoundToInt(camera.y / 96f);
                this.radiusX = radiusX;
                this.radiusY = radiusY;
                Remote = remote;
            }

            internal bool NativeContains(ChunkedGameObject chunk) =>
                (long)chunk.chunk_x_max - x > -(long)radiusX && (long)chunk.chunk_x_min - x < radiusX &&
                (long)chunk.chunk_y_max - y > -(long)radiusY && (long)chunk.chunk_y_min - y < radiusY;

            // ClearChunksList does not clear vanilla's retained changed-object
            // queue. A chunk left from a replaced world must not become visible
            // again through the independent native-camera arm, so both arms
            // require the exact captured game, save and world root to still be
            // live and the chunk to belong to that root. The identities are
            // compared again after the hierarchy query, which can run native
            // callbacks.
            internal bool ChunkInCurrentWorld(ChunkedGameObject chunk)
            {
                MainGame capturedGame = game;
                GameSave capturedSave = save;
                Transform capturedRoot = worldRoot;
                if (!IsAlive(capturedGame) || capturedSave == null ||
                    !IsAlive(capturedRoot) || !IsAlive(chunk))
                    return false;
                try
                {
                    if (!ReferenceEquals(MainGame.me, capturedGame) ||
                        !ReferenceEquals(capturedGame.save, capturedSave) ||
                        !ReferenceEquals(capturedGame.world_root, capturedRoot))
                        return false;
                    Transform transform = chunk != null ? chunk.transform : null;
                    if (!IsAlive(transform) || !transform.IsChildOf(capturedRoot))
                        return false;
                    return IsAlive(capturedGame) && IsAlive(capturedRoot) &&
                        IsAlive(chunk) && IsAlive(transform) &&
                        ReferenceEquals(chunk.transform, transform) &&
                        ReferenceEquals(MainGame.me, capturedGame) &&
                        ReferenceEquals(capturedGame.save, capturedSave) &&
                        ReferenceEquals(capturedGame.world_root, capturedRoot);
                }
                catch (Exception)
                {
                    return false;
                }
            }

            private static bool IsAlive(UnityEngine.Object value) =>
                !ReferenceEquals(value, null) && value != null;
        }

        private static OnlineChunkInterestCapture Capture(ChunkManager manager)
        {
            // Second guard for owner decision 71. The combined local split-screen and
            // online mix is refused at its entry points (LocalCoopOnlineMixPolicy), so
            // this Empty return is a backstop: no remote chunk union is captured while
            // local co-op is on. Keep it until the mix is designed and tested.
            if (LocalCoop.LocalCoopManager.Instance?.IsLocalCoopEnabled == true)
                return OnlineChunkInterestCapture.Empty;
            return SteamP2PManager.Instance?.CaptureOnlineChunkInterest(
                manager.visible_chunk_radius_x, manager.visible_chunk_radius_y) ?? OnlineChunkInterestCapture.Empty;
        }

        // Vanilla calls this on the main thread after refreshing its camera and
        // before releasing the background worker. Do not recapture mid-pass.
        [HarmonyPatch("StartThread"), HarmonyPrefix]
        internal static void Publish(ChunkManager __instance, bool ____thread_calculating)
        {
            if (!____thread_calculating)
            {
                var snapshot = Capture(__instance).Snapshot;
                if (snapshot.Count > 0) Volatile.Write(ref remoteResultsMayBeQueued, 1);
                Volatile.Write(ref published, snapshot);
            }
        }

        [HarmonyPatch("UpdateThreadFunction"), HarmonyPrefix]
        internal static void BeginWorker(out OnlineChunkInterestSnapshot __state)
        {
            __state = workerPass;
            workerPass = Volatile.Read(ref published);
        }

        [HarmonyPatch("UpdateThreadFunction"), HarmonyFinalizer]
        internal static void EndWorker(OnlineChunkInterestSnapshot __state)
        {
            // Keep this even on abort: native may already have enqueued objects.
            Volatile.Write(ref completed, workerPass ?? OnlineChunkInterestSnapshot.Empty);
            workerPass = __state;
        }

        // Called only by the surgical native-predicate transpiler. No Unity
        // property, authority lookup, allocation or logging on this hot path.
        internal static bool IncludeRemoteVisibility(bool nativeVisible, ChunkedGameObject chunk) =>
            nativeVisible || (workerPass != null && workerPass.Contains(
                chunk.chunk_x_min, chunk.chunk_x_max, chunk.chunk_y_min, chunk.chunk_y_max));

        [HarmonyPatch("UpdateObjectsVisibility"), HarmonyPrefix]
        internal static void BeginVisibility(ChunkManager __instance, Vector3 ____camera_pos,
            List<ChunkedGameObject> ____changed_objs, out VisibilityBatch __state)
        {
            __state = visibilityBatch;
            visibilityBatch = null;
            if (____changed_objs.Count == 0) return;
            // Re-capture on the main thread: a worker's result is not permission
            // to wake an old world's objects or a departed player's area.
            var remote = Capture(__instance);
            if (remote.Snapshot.Count > 0 || Volatile.Read(ref remoteResultsMayBeQueued) != 0)
            {
                MainGame game = MainGame.me;
                GameSave save = game != null ? game.save : null;
                Transform worldRoot = game != null ? game.world_root : null;
                visibilityBatch = new VisibilityBatch(game, save, worldRoot, ____camera_pos,
                    __instance.visible_chunk_radius_x, __instance.visible_chunk_radius_y, remote);
            }
        }

        [HarmonyPatch("UpdateObjectsVisibility"), HarmonyFinalizer]
        internal static void EndVisibility(VisibilityBatch __state) => visibilityBatch = __state;

        [HarmonyPatch("UpdateObjectsVisibility"), HarmonyPostfix]
        internal static void VisibilityApplied(List<ChunkedGameObject> ____changed_objs)
        {
            // Another Harmony prefix may skip native queue consumption while
            // this postfix still runs. Retain cleanup until pending work drains.
            if (____changed_objs.Count == 0 &&
                Volatile.Read(ref completed).Count == 0 && Volatile.Read(ref published).Count == 0)
                Volatile.Write(ref remoteResultsMayBeQueued, 0);
        }

        internal static void RevalidateVisibility(ChunkedGameObject chunk)
        {
            var batch = visibilityBatch;
            if (batch == null || !IsAlive(chunk) || chunk.destroyed ||
                chunk.pending_to_remove || !chunk.can_go_inactive) return;
            var local = LocalCoop.LocalCoopManager.Instance;
            if (local?.IsLocalCoopEnabled == true && local.Player2 != null &&
                chunk.gameObject == local.Player2.gameObject) return;
            if (!batch.ChunkInCurrentWorld(chunk))
            {
                if (IsAlive(chunk)) chunk.obj_visible = false;
                return;
            }

            bool nativeVisible = batch.NativeContains(chunk);
            bool remoteVisible = !nativeVisible && batch.Remote.ContainsCurrent(chunk);

            // The remote-interest query may re-enter through its authority
            // reader. Recheck the exact world and Unity lifetimes after it, at
            // the final visibility-write boundary, while preserving the native
            // camera contribution for a current-world chunk.
            if (!IsAlive(chunk)) return;
            if (chunk.destroyed || chunk.pending_to_remove || !chunk.can_go_inactive)
                return;
            bool currentWorld = batch.ChunkInCurrentWorld(chunk);
            if (!IsAlive(chunk)) return;
            chunk.obj_visible = currentWorld && (nativeVisible || remoteVisible);
        }

        private static bool IsAlive(UnityEngine.Object value) =>
            !ReferenceEquals(value, null) && value != null;

        [HarmonyPatch("ClearChunksList"), HarmonyPrefix]
        internal static void Invalidate() => Volatile.Write(ref published, OnlineChunkInterestSnapshot.Empty);

        [HarmonyPatch("OnDestroy"), HarmonyPrefix]
        internal static void Destroy() => Invalidate();
    }

    [HarmonyPatch(typeof(ChunkedGameObject), "UpdateVisibility")]
    internal static class OnlineChunkVisibilityApplyPatch
    {
        [HarmonyPrefix]
        internal static void Prefix(ChunkedGameObject __instance)
        {
            long section = GraveyardKeeperCoop.Utils.FrameProfiler.BeginSection();
            try { OnlineChunkInterestPatches.RevalidateVisibility(__instance); }
            finally { GraveyardKeeperCoop.Utils.FrameProfiler.EndSection("Hot.ChunkVisibility", section); }
        }
    }
}
