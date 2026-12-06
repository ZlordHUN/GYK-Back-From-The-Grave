using System;
using BepInEx.Configuration;
using GraveyardKeeperCoop.Multiplayer.Characters;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class CosmeticsSync
    {
        internal bool TryCaptureLegacyImportDefaultAppearance(
            ulong authenticatedSteamId,
            Func<bool> producerCurrent,
            out CharacterCosmeticsState state,
            out string error)
        {
            state = null;
            if (!TryCaptureNativeBootstrapDefaultAppearanceCore(
                    authenticatedSteamId, producerCurrent, useNeutralFallback: true,
                    out NativeBootstrapAppearanceCapture capture, out error) ||
                capture == null || !capture.IsCurrent(producerCurrent))
                return false;
            state = capture.State;
            return state != null && producerCurrent();
        }

        /// <summary>
        /// Reads the local default appearance without changing the installed
        /// character scope, driver, cached default, preview, config, or network.
        /// The Steam ID is supplied by the already authenticated bootstrap owner;
        /// this method never performs a second account lookup.
        /// </summary>
        internal bool TryCaptureNativeBootstrapDefaultAppearance(
            ulong authenticatedSteamId,
            Func<bool> producerCurrent,
            out NativeBootstrapAppearanceCapture capture,
            out string error) =>
            TryCaptureNativeBootstrapDefaultAppearanceCore(authenticatedSteamId,
                producerCurrent, useNeutralFallback: false, out capture, out error);

        private bool TryCaptureNativeBootstrapDefaultAppearanceCore(
            ulong authenticatedSteamId,
            Func<bool> producerCurrent,
            bool useNeutralFallback,
            out NativeBootstrapAppearanceCapture capture,
            out string error)
        {
            capture = null;
            error = "fresh default appearance is unavailable";
            bool ProducerCurrent() => producerCurrent != null && producerCurrent() &&
                ReferenceEquals(CosmeticsSync.Instance, this);
            if (authenticatedSteamId == 0UL || !CharacterCosmeticsState.EnsureCoverage() ||
                !ProducerCurrent())
            {
                error = "fresh default appearance has no current authenticated owner";
                return false;
            }

            ModConfig config = ModConfig.Instance;
            ConfigEntry<int>[] entries = GetNativeBootstrapAppearanceEntries(config);
            int[] values;
            bool PinnedInputsMatch(int sampledCount, int[] sampledValues)
            {
                if (!ReferenceEquals(CosmeticsSync.Instance, this) ||
                    !ReferenceEquals(ModConfig.Instance, config))
                    return false;
                if (config == null)
                {
                    if (entries != null || sampledCount < 0 ||
                        sampledCount > CharacterCosmeticsState.EncodedSize)
                        return false;
                    if (sampledCount == 0) return true;
                    PlayerCosmetics fallback = GetDefaultFallback(
                        authenticatedSteamId, useNeutralFallback);
                    if (fallback == null) return false;
                    int[] currentFallbackValues =
                        GetNativeBootstrapAppearanceValues(fallback);
                    for (int index = 0; index < sampledCount; index++)
                        if (sampledValues == null ||
                            currentFallbackValues[index] != sampledValues[index])
                            return false;
                    return true;
                }

                ConfigEntry<int>[] currentEntries =
                    GetNativeBootstrapAppearanceEntries(config);
                if (entries == null || currentEntries == null ||
                    entries.Length != CharacterCosmeticsState.EncodedSize ||
                    currentEntries.Length != entries.Length)
                    return false;
                for (int index = 0; index < entries.Length; index++)
                {
                    if (entries[index] == null ||
                        !ReferenceEquals(entries[index], currentEntries[index]))
                        return false;
                    if (index < sampledCount &&
                        (sampledValues == null ||
                         entries[index].Value != sampledValues[index]))
                        return false;
                }
                return true;
            }
            bool CurrentWithPinnedInputs(int sampledCount, int[] sampledValues) =>
                ProducerCurrent() &&
                PinnedInputsMatch(sampledCount, sampledValues);

            if (config == null)
            {
                PlayerCosmetics fallback = GetDefaultFallback(
                    authenticatedSteamId, useNeutralFallback);
                if (fallback == null ||
                    !CurrentWithPinnedInputs(0, null))
                {
                    error = "fresh default appearance fallback changed during capture";
                    return false;
                }
                values = GetNativeBootstrapAppearanceValues(fallback);
            }
            else
            {
                if (entries == null)
                {
                    error = "fresh default appearance config is incomplete";
                    return false;
                }
                values = new int[CharacterCosmeticsState.EncodedSize];
                for (int index = 0; index < entries.Length; index++)
                {
                    // Recheck the entire pinned root after the callback and
                    // before reading this lane. A callback that replaces an
                    // earlier root must stop the capture before any stale value
                    // is read.
                    if (!CurrentWithPinnedInputs(index, values) ||
                        entries[index] == null)
                    {
                        error = "fresh default appearance config changed during capture";
                        return false;
                    }
                    values[index] = entries[index].Value;
                    // ConfigEntry.Value access is treated as callback-capable.
                    // Fence the root and every value read so far immediately,
                    // before another producer callback can run or another
                    // entry can be read.
                    if (!PinnedInputsMatch(index + 1, values))
                    {
                        error = "fresh default appearance config changed during capture";
                        return false;
                    }
                }
            }

            if (!CharacterCosmeticsState.TryCreate(values,
                    out CharacterCosmeticsState state) ||
                !CurrentWithPinnedInputs(values.Length, values))
            {
                error = "fresh default appearance values are invalid or stale";
                return false;
            }

            var candidate = new NativeBootstrapAppearanceCapture(
                this, config, entries, authenticatedSteamId, values, state,
                useNeutralFallback);
            if (!candidate.IsCurrent(producerCurrent))
            {
                error = "fresh default appearance changed before it could be frozen";
                return false;
            }
            capture = candidate;
            error = string.Empty;
            return true;
        }

        private static PlayerCosmetics GetDefaultFallback(ulong authenticatedSteamId,
            bool useNeutralFallback) =>
            (useNeutralFallback ? PlayerCosmetics.Default :
                PlayerCosmetics.FromSteamID(authenticatedSteamId))?.Clamped();

        private static ConfigEntry<int>[] GetNativeBootstrapAppearanceEntries(
            ModConfig config)
        {
            if (config == null) return null;
            return new[]
            {
                config.PlayerPantsColor, config.PlayerShirtColor,
                config.PlayerHairColor, config.PlayerSkinTone,
                config.PlayerEyeColor, config.PlayerPantsTone,
                config.PlayerShirtTone, config.PlayerHairTone,
                config.PlayerSkinShade, config.PlayerEyeTone,
            };
        }

        private static int[] GetNativeBootstrapAppearanceValues(
            PlayerCosmetics cosmetics)
        {
            return new[]
            {
                cosmetics.PantsColor, cosmetics.ShirtColor,
                cosmetics.HairColor, cosmetics.SkinTone,
                cosmetics.EyeColor, cosmetics.PantsTone,
                cosmetics.ShirtTone, cosmetics.HairTone,
                cosmetics.SkinShade, cosmetics.EyeTone,
            };
        }

        internal sealed class NativeBootstrapAppearanceCapture
        {
            private readonly CosmeticsSync manager;
            private readonly ModConfig config;
            private readonly ConfigEntry<int>[] entries;
            private readonly int[] values;
            private readonly bool useNeutralFallback;

            internal NativeBootstrapAppearanceCapture(
                CosmeticsSync manager,
                ModConfig config,
                ConfigEntry<int>[] entries,
                ulong authenticatedSteamId,
                int[] capturedValues,
                CharacterCosmeticsState state,
                bool neutralFallback)
            {
                this.manager = manager;
                this.config = config;
                this.entries = entries == null
                    ? null
                    : (ConfigEntry<int>[])entries.Clone();
                values = (int[])capturedValues.Clone();
                AuthenticatedSteamId = authenticatedSteamId;
                State = state;
                useNeutralFallback = neutralFallback;
            }

            internal ulong AuthenticatedSteamId { get; }
            internal CharacterCosmeticsState State { get; }

            internal bool IsCurrent(Func<bool> producerCurrent)
            {
                return producerCurrent != null && producerCurrent() &&
                    IsPassivelyCurrent() && producerCurrent() &&
                    IsPassivelyCurrent();
            }

            internal bool IsPassivelyCurrent()
            {
                if (!ReferenceEquals(CosmeticsSync.Instance, manager) ||
                    !ReferenceEquals(ModConfig.Instance, config))
                    return false;
                int[] currentValues;
                if (config == null)
                {
                    PlayerCosmetics fallback = GetDefaultFallback(
                        AuthenticatedSteamId, useNeutralFallback);
                    if (fallback == null) return false;
                    currentValues = GetNativeBootstrapAppearanceValues(fallback);
                }
                else
                {
                    ConfigEntry<int>[] currentEntries =
                        GetNativeBootstrapAppearanceEntries(config);
                    if (entries == null || currentEntries == null ||
                        entries.Length != currentEntries.Length)
                        return false;
                    currentValues = new int[entries.Length];
                    for (int index = 0; index < entries.Length; index++)
                    {
                        if (entries[index] == null ||
                            !ReferenceEquals(entries[index], currentEntries[index]))
                            return false;
                        currentValues[index] = entries[index].Value;
                        if (currentValues[index] != values[index])
                            return false;
                    }
                }

                if (currentValues.Length != values.Length) return false;
                for (int index = 0; index < values.Length; index++)
                    if (currentValues[index] != values[index]) return false;
                return CharacterCosmeticsState.EnsureCoverage();
            }
        }
    }
}
