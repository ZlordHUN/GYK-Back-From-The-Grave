using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using UnityEngine;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// A save runs in one frame: the game delays one frame after the save
    /// indicator appears, then serializes and writes the whole world at once.
    /// Before serializing, the game forces a full garbage collection and an
    /// asset unload. With the co-op mod's larger managed heap each is a full
    /// heap scan: the unload alone took 738 ms in a 2-player test and freed 26
    /// assets. Both are skipped; the runtime still collects whenever it needs
    /// to, and nothing else depends on the unload.
    ///
    /// Every save also logs when each stage finished and how many collections
    /// it caused ("[SaveTiming]"), so a slow save names its slow step.
    /// </summary>
    [HarmonyPatch]
    public static class SaveTimingPatches
    {
        private static readonly Stopwatch Clock = new Stopwatch();
        private static int startFrame;
        private static int startCollections;
        private static int lastCollections;
        private static long lastMs;
        private static bool active;

        private static void Begin(string stage)
        {
            try
            {
                Clock.Reset();
                Clock.Start();
                startFrame = FrameOrZero();
                startCollections = GC.CollectionCount(0);
                lastCollections = startCollections;
                lastMs = 0L;
                active = true;
                CoopMod.Logger.LogInfo("[SaveTiming] " + stage + " (frame " + startFrame + ")");
            }
            catch (Exception)
            {
                active = false;
            }
        }

        private static void Mark(string stage, bool end = false)
        {
            if (!active) return;
            try
            {
                long now = Clock.ElapsedMilliseconds;
                int collections = GC.CollectionCount(0);
                CoopMod.Logger.LogInfo("[SaveTiming] " + stage + ": +" + (now - lastMs) + " ms" +
                    (collections != lastCollections ? " (" + (collections - lastCollections) + " GC)" : string.Empty) +
                    ", total " + now + " ms, frame +" + (FrameOrZero() - startFrame) +
                    (end ? ", " + (collections - startCollections) + " GC in all" : string.Empty));
                lastMs = now;
                lastCollections = collections;
            }
            catch (Exception)
            {
                end = true;
            }
            if (end)
            {
                active = false;
                Clock.Stop();
            }
        }

        // The timing log runs inside every save, so it must never make one fail.
        // Outside the Unity player (the native new-game test host) the frame
        // counter is missing, and reading it throws while the reading method
        // compiles; keeping the read in its own method lets that be caught here.
        private static int FrameOrZero()
        {
            try { return ReadFrame(); }
            catch (Exception) { return 0; }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int ReadFrame() => Time.frameCount;

        [HarmonyPatch(typeof(PlatformSpecific), nameof(PlatformSpecific.SaveGame))]
        [HarmonyPrefix]
        [HarmonyPriority(900)]
        public static void SaveGame_Prefix() => Begin("Save requested");

        [HarmonyPatch(typeof(PlatformSpecific), "SaveSlotInfoAndData")]
        [HarmonyPrefix]
        [HarmonyPriority(900)]
        public static void SaveSlotInfoAndData_Prefix() => Mark("Native write starts");

        [HarmonyPatch(typeof(PlatformSpecific), "SaveGameDataToSlot")]
        [HarmonyPrefix]
        [HarmonyPriority(900)]
        public static void SaveGameDataToSlot_FirstPrefix() => Mark("Slot info written");

        [HarmonyPatch(typeof(PlatformSpecific), "SaveGameDataToSlot")]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.Last)]
        public static void SaveGameDataToSlot_LastPrefix() => Mark("Mod checks before the data write");

        [HarmonyPatch(typeof(GameSave), nameof(GameSave.ToBinary))]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.Last)]
        public static void ToBinary_Prefix() => Mark("Save prepared");

        [HarmonyPatch(typeof(GameSave), nameof(GameSave.ToBinary))]
        [HarmonyPostfix]
        [HarmonyPriority(900)]
        public static void ToBinary_Postfix() => Mark("World serialized");

        [HarmonyPatch(typeof(PlatformSpecific), "SaveGameDataToSlot")]
        [HarmonyPostfix]
        [HarmonyPriority(900)]
        public static void SaveGameDataToSlot_FirstPostfix() => Mark("File written and completion callbacks run");

        [HarmonyPatch(typeof(PlatformSpecific), "SaveGameDataToSlot")]
        [HarmonyFinalizer]
        [HarmonyPriority(Priority.Last)]
        public static Exception SaveGameDataToSlot_Finalizer(Exception __exception)
        {
            Mark("Mod steps after the data write");
            return __exception;
        }

        [HarmonyPatch(typeof(PlatformSpecific), "SaveSlotInfoAndData")]
        [HarmonyFinalizer]
        [HarmonyPriority(Priority.Last)]
        public static Exception SaveSlotInfoAndData_Finalizer(Exception __exception)
        {
            Mark("Save finished", end: true);
            return __exception;
        }

        [HarmonyPatch(typeof(PlatformSpecific), "SaveGameDataToSlot")]
        [HarmonyTranspiler]
        public static IEnumerable<CodeInstruction> SkipForcedCleanup_Transpiler(
            IEnumerable<CodeInstruction> instructions)
        {
            MethodInfo collect = AccessTools.Method(typeof(GC), nameof(GC.Collect), Type.EmptyTypes);
            MethodInfo unload = AccessTools.Method(typeof(Resources), nameof(Resources.UnloadUnusedAssets));
            int skipped = 0;
            foreach (CodeInstruction instruction in instructions)
            {
                if (collect != null && instruction.Calls(collect))
                {
                    // Keep the instruction (and any labels on it) as a no-op.
                    instruction.opcode = OpCodes.Nop;
                    instruction.operand = null;
                    skipped++;
                }
                else if (unload != null && instruction.Calls(unload))
                {
                    // The game discards the returned AsyncOperation with a pop.
                    instruction.opcode = OpCodes.Ldnull;
                    instruction.operand = null;
                    skipped++;
                }
                yield return instruction;
            }
            CoopMod.Logger.LogInfo("[SaveTiming] Save skips the forced garbage collection and asset unload (" +
                skipped + " of 2 calls found).");
        }
    }
}
