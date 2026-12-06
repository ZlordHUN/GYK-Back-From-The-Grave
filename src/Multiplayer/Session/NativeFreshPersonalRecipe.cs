using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Immutable fresh personal defaults read from one admitted native
    /// fresh-state source: scalar resources, maximum stats, the raw parameter
    /// vectors, the default toolbar, and the game version. It carries no Steam
    /// ID, appearance, position, campaign, transport, install, or gameplay
    /// authority. Every use must re-check <see cref="IsCurrent"/>; a disposed
    /// or drifted source refuses instead of supplying stale defaults.
    /// </summary>
    internal sealed class NativeFreshPersonalRecipe
    {
        internal const int MaximumParameters = 64;
        internal const int MaximumParameterKeyLength = 128;
        internal const int ToolbarSlotCount = 4;

        private readonly string[] parameterKeys;
        private readonly float[] parameterValues;
        private readonly string[] defaultToolbar;
        private readonly Func<bool> sourceCurrent;

        private NativeFreshPersonalRecipe(Func<bool> ownedSourceCurrent,
            float health, float money, float progress, float durability,
            int maximumHealth, int maximumEnergy, int maximumSanity,
            string[] ownedKeys, float[] ownedValues, string[] ownedToolbar,
            float gameVersion)
        {
            sourceCurrent = ownedSourceCurrent;
            Health = health;
            Money = money;
            Progress = progress;
            Durability = durability;
            MaximumHealth = maximumHealth;
            MaximumEnergy = maximumEnergy;
            MaximumSanity = maximumSanity;
            parameterKeys = ownedKeys;
            parameterValues = ownedValues;
            defaultToolbar = ownedToolbar;
            GameVersion = gameVersion;
        }

        internal float Health { get; }
        internal float Money { get; }
        internal float Progress { get; }
        internal float Durability { get; }
        internal int MaximumHealth { get; }
        internal int MaximumEnergy { get; }
        internal int MaximumSanity { get; }
        internal float GameVersion { get; }
        internal int ParameterCount => parameterKeys.Length;

        internal bool IsCurrent()
        {
            try { return sourceCurrent != null && sourceCurrent(); }
            catch (Exception) { return false; }
        }

        internal string[] CopyParameterKeys() => (string[])parameterKeys.Clone();
        internal float[] CopyParameterValues() => (float[])parameterValues.Clone();
        internal string[] CopyDefaultToolbar() => (string[])defaultToolbar.Clone();

        /// <summary>
        /// Exact raw-vector lookup without key canonicalization; an absent key
        /// yields the caller's missing default and present=false.
        /// </summary>
        internal bool TryGetParameter(string key, float missingDefault,
            out float value, out bool present)
        {
            value = missingDefault;
            present = false;
            if (string.IsNullOrEmpty(key)) return false;
            for (int i = 0; i < parameterKeys.Length; i++)
            {
                if (!string.Equals(parameterKeys[i], key, StringComparison.Ordinal))
                    continue;
                value = parameterValues[i];
                present = true;
                return IsFinite(value);
            }
            return true;
        }

        /// <summary>
        /// Freezes producer-supplied values after bounding them. The producer
        /// remains the only authority for what the installed defaults are; this
        /// factory only rejects malformed or unbounded content.
        /// </summary>
        internal static bool TryCreate(Func<bool> sourceCurrent,
            float health, float money, float progress, float durability,
            int maximumHealth, int maximumEnergy, int maximumSanity,
            string[] keys, float[] values, string[] toolbar, float gameVersion,
            out NativeFreshPersonalRecipe recipe)
        {
            recipe = null;
            if (sourceCurrent == null || keys == null || values == null ||
                toolbar == null || keys.Length != values.Length ||
                keys.Length > MaximumParameters ||
                toolbar.Length != ToolbarSlotCount ||
                !IsFinite(health) || !IsFinite(money) || !IsFinite(progress) ||
                !IsFinite(durability) || !IsFinite(gameVersion) ||
                maximumHealth <= 0 || maximumEnergy <= 0 || maximumSanity <= 0)
                return false;

            try
            {
                var frozenKeys = (string[])keys.Clone();
                var frozenValues = (float[])values.Clone();
                var frozenToolbar = (string[])toolbar.Clone();
                var seen = new HashSet<string>(StringComparer.Ordinal);
                for (int i = 0; i < frozenKeys.Length; i++)
                {
                    string key = frozenKeys[i];
                    if (string.IsNullOrEmpty(key) ||
                        key.Length > MaximumParameterKeyLength ||
                        !seen.Add(key) || !IsFinite(frozenValues[i]))
                        return false;
                    foreach (char ch in key)
                        if (char.IsControl(ch)) return false;
                }
                for (int i = 0; i < frozenToolbar.Length; i++)
                {
                    string slot = frozenToolbar[i];
                    if (slot != null && (slot.Length > MaximumParameterKeyLength ||
                        HasControlCharacter(slot)))
                        return false;
                }
                if (!sourceCurrent()) return false;
                recipe = new NativeFreshPersonalRecipe(sourceCurrent, health, money,
                    progress, durability, maximumHealth, maximumEnergy, maximumSanity,
                    frozenKeys, frozenValues, frozenToolbar, gameVersion);
                return true;
            }
            catch (Exception)
            {
                recipe = null;
                return false;
            }
        }

        private static bool HasControlCharacter(string value)
        {
            foreach (char ch in value)
                if (char.IsControl(ch)) return true;
            return false;
        }

        private static bool IsFinite(float value) =>
            !float.IsNaN(value) && !float.IsInfinity(value);
    }
}
