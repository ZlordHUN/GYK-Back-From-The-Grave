using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using BepInEx;
using Steamworks;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Multiplayer.Ownership;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Persists machine/account-local player GameRes values independently from
    /// campaign saves and Steam-ID character records. A downloaded host save is
    /// never allowed to become the baseline for these fields.
    /// </summary>
    internal static class LocalConfigurationGameResStore
    {
        private const int FormatVersion = 2;
        private const int LegacyFormatVersion = 1;
        private const int MaxValues = 512;
        private const long MaxStoreBytes = 1024L * 1024L;
        private const float MaxValueMagnitude = 1000000000f;
        private const string FilePrefix = "gkcoop_local_player_params_v1";
        private const string ShowBodyPartsKey = "show_q_bparts";
        private static readonly byte[] Magic = Encoding.ASCII.GetBytes("GKLC");
        private static readonly object Sync = new object();
        private sealed class StoreWriteGeneration
        {
            internal int ActiveWriters;
            internal long Value;
        }
        private static readonly Dictionary<string, StoreWriteGeneration>
            StoreGenerations = new Dictionary<string, StoreWriteGeneration>(
                StringComparer.Ordinal);
        private static readonly Dictionary<string, float> Values =
            new Dictionary<string, float>(StringComparer.Ordinal);
        private static readonly FieldInfo GameResTypesField =
            typeof(GameRes).GetField("_res_type",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
        private static readonly FieldInfo GameResValuesField =
            typeof(GameRes).GetField("_res_v",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
        private static readonly FieldInfo[] GameResScalarFields =
        {
            typeof(GameRes).GetField("_hp",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly),
            typeof(GameRes).GetField("_progress",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly),
            typeof(GameRes).GetField("_money",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly),
            typeof(GameRes).GetField("_durability",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
        };
        private static string loadedPath = string.Empty;
        private static bool loaded;
        private static StoreLoadState loadState;
        private static ShowBodyPartsState showBodyPartsState =
            ShowBodyPartsState.Unmigrated;
        private static int captureSuppressionDepth;

        private enum StoreLoadState
        {
            Missing,
            Valid,
            Corrupt
        }

        // Version 1 had no representation for the key's original absence.
        // Keep that state distinct until one trusted own-save migration writes
        // either a present finite number or an intentional absence.
        private enum ShowBodyPartsState : byte
        {
            Unmigrated = 0,
            IntentionallyAbsent = 1,
            Present = 2
        }

        private sealed class StorePin
        {
            internal GameRes Source;
            internal Func<bool> IsCurrentCallback;
            internal string ConfigRoot;
            internal string Path;
            internal bool SteamInitialized;
            internal ulong AccountId;
            internal bool SessionActive;
            internal ulong SessionGeneration;
            internal SteamIdCharacterHandle LocalHandle;

            internal bool IsCurrent()
            {
                try
                {
                    if (Source == null || IsCurrentCallback == null ||
                        !IsCurrentCallback() ||
                        !string.Equals(Paths.ConfigPath, ConfigRoot,
                            StringComparison.Ordinal) ||
                        SteamManager.Initialized != SteamInitialized ||
                        SteamIdCharacterResolver.IsSessionActive != SessionActive ||
                        SteamIdCharacterResolver.SessionGeneration != SessionGeneration)
                        return false;

                    if (SessionActive)
                    {
                        if (!SteamInitialized || LocalHandle == null ||
                            !SteamIdCharacterResolver.TryResolveLocal(
                                out SteamIdCharacterHandle current,
                                out CharacterHandleFailure failure) ||
                            failure != CharacterHandleFailure.None ||
                            !ReferenceEquals(current, LocalHandle) ||
                            current.SteamId != AccountId)
                            return false;
                    }
                    else if (SteamInitialized &&
                        SteamUser.GetSteamID().m_SteamID != AccountId)
                    {
                        return false;
                    }

                    return IsCurrentCallback() &&
                        string.Equals(Paths.ConfigPath, ConfigRoot,
                            StringComparison.Ordinal) &&
                        SteamManager.Initialized == SteamInitialized &&
                        SteamIdCharacterResolver.IsSessionActive == SessionActive &&
                        SteamIdCharacterResolver.SessionGeneration == SessionGeneration;
                }
                catch (Exception)
                {
                    return false;
                }
            }
        }

        private sealed class GameResVectorSnapshot
        {
            internal GameRes Bag;
            internal List<string> Types;
            internal List<float> Values;
            internal string[] OriginalTypes;
            internal float[] OriginalValues;
            internal float[] OriginalScalars;
            internal Dictionary<string, int> IndexByCanonicalKey;

            internal bool HasPinnedListsAndScalars()
            {
                try
                {
                    return Bag != null && GameResTypesField != null &&
                        GameResValuesField != null &&
                        ReferenceEquals(GameResTypesField.GetValue(Bag), Types) &&
                        ReferenceEquals(GameResValuesField.GetValue(Bag), Values) &&
                        ScalarsMatch(OriginalScalars);
                }
                catch (Exception)
                {
                    return false;
                }
            }

            internal bool IsUnchanged()
            {
                return HasPinnedListsAndScalars() &&
                    Matches(OriginalTypes, OriginalValues);
            }

            internal bool Matches(IList<string> expectedTypes,
                IList<float> expectedValues)
            {
                if (!HasPinnedListsAndScalars() || expectedTypes == null ||
                    expectedValues == null || Types.Count != expectedTypes.Count ||
                    Values.Count != expectedValues.Count ||
                    Types.Count != Values.Count)
                    return false;

                for (int index = 0; index < Types.Count; index++)
                {
                    if (!string.Equals(Types[index], expectedTypes[index],
                            StringComparison.Ordinal) ||
                        !SameFloatBits(Values[index], expectedValues[index]))
                        return false;
                }
                return true;
            }

            internal bool TryGetValue(string canonicalKey, out float value)
            {
                value = 0f;
                if (IndexByCanonicalKey == null ||
                    !IndexByCanonicalKey.TryGetValue(canonicalKey, out int index))
                    return false;
                value = OriginalValues[index];
                return true;
            }

            internal List<string> CopyUnrelatedTypes()
            {
                var result = new List<string>(OriginalTypes.Length);
                for (int index = 0; index < OriginalTypes.Length; index++)
                {
                    if (StateOwnershipPolicy
                            .ClassifyPlayerGameResParameter(OriginalTypes[index])
                            .Ownership != StateOwnershipKind.LocalConfiguration)
                        result.Add(OriginalTypes[index]);
                }
                return result;
            }

            internal List<float> CopyUnrelatedValues()
            {
                var result = new List<float>(OriginalValues.Length);
                for (int index = 0; index < OriginalTypes.Length; index++)
                {
                    if (StateOwnershipPolicy
                            .ClassifyPlayerGameResParameter(OriginalTypes[index])
                            .Ownership != StateOwnershipKind.LocalConfiguration)
                        result.Add(OriginalValues[index]);
                }
                return result;
            }

            private bool ScalarsMatch(float[] expected)
            {
                if (expected == null || expected.Length != GameResScalarFields.Length)
                    return false;
                for (int index = 0; index < GameResScalarFields.Length; index++)
                {
                    FieldInfo field = GameResScalarFields[index];
                    if (field == null ||
                        !SameFloatBits((float)field.GetValue(Bag), expected[index]))
                        return false;
                }
                return true;
            }
        }

        public static bool ApplyForJoiner(GameRes target, out string error,
            Func<bool> canApply)
        {
            error = "Local player preferences could not be isolated.";
            if (!TryCaptureVector(target, out GameResVectorSnapshot vector))
                return false;

            lock (Sync)
            {
                try
                {
                    if (CharacterProfileInstallContext.IsPlayerInstallTarget(target) &&
                        !CharacterProfileInstallContext
                            .IsActivePreparedLocalDeviceTarget(target))
                        throw new InvalidOperationException(
                            "A player GameRes requires its prepared LocalDevice lane.");
                    StorePin pin = CreatePin(target, canApply);
                    EnsureLoaded(pin);
                    RequireCurrent(pin);
                    if (loadState == StoreLoadState.Corrupt)
                    {
                        throw new InvalidDataException(
                            "The local preference record and its recovery copies are corrupt.");
                    }
                    if (!vector.IsUnchanged())
                        throw new InvalidOperationException(
                            "The prepared local-device GameRes vector changed before apply.");

                    var capturedValues = new Dictionary<string, float>(
                        Values, StringComparer.Ordinal);
                    ReplaceTargetFromStore(target, vector, capturedValues,
                        showBodyPartsState, pin);
                    error = string.Empty;
                    return true;
                }
                catch (Exception ex)
                {
                    CoopMod.Logger.LogError(
                        $"[LocalPlayerConfig] Joiner apply failed: {ex.Message}");
                    return false;
                }
            }
        }

        public static void SeedOrApplyTrustedLocalSave(GameRes target,
            Func<bool> canApply)
        {
            if (!TryCaptureVector(target, out GameResVectorSnapshot vector))
                return;

            lock (Sync)
            {
                try
                {
                    StorePin pin = CreatePin(target, canApply);
                    EnsureLoaded(pin);
                    RequireCurrent(pin);
                    if (!vector.IsUnchanged())
                        throw new InvalidOperationException(
                            "The trusted local GameRes vector changed before preference migration.");

                    if (loadState == StoreLoadState.Missing ||
                        loadState == StoreLoadState.Corrupt)
                    {
                        StoreRecord seeded = CaptureAll(vector);
                        SaveRecord(pin, seeded, vector.IsUnchanged);
                        CommitRecord(seeded, pin.Path);
                        CoopMod.Logger.LogInfo(
                            "[LocalPlayerConfig] Seeded local preferences from a trusted local save");
                        return;
                    }

                    if (showBodyPartsState == ShowBodyPartsState.Unmigrated)
                    {
                        StoreRecord migrated = CloneRecord(Values,
                            showBodyPartsState);
                        CaptureShowBodyParts(vector, migrated);
                        SaveRecord(pin, migrated, vector.IsUnchanged);
                        CommitRecord(migrated, pin.Path);
                        ReplaceTargetFromStore(target, vector,
                            new Dictionary<string, float>(migrated.Values,
                                StringComparer.Ordinal),
                            migrated.ShowBodyParts, pin);
                        CoopMod.Logger.LogInfo(
                            "[LocalPlayerConfig] Migrated show_q_bparts from a trusted local save");
                        return;
                    }

                    var capturedValues = new Dictionary<string, float>(
                        Values, StringComparer.Ordinal);
                    ReplaceTargetFromStore(target, vector, capturedValues,
                        showBodyPartsState, pin);
                }
                catch (Exception ex)
                {
                    // A local/host load must not be made unusable by an optional
                    // preference-store failure. No network state is accepted here.
                    CoopMod.Logger.LogWarning(
                        $"[LocalPlayerConfig] Trusted local apply skipped: {ex.Message}");
                }
            }
        }

        public static void CaptureMutation(GameRes source, string rawKey,
            Func<bool> canCapture)
        {
            if (source == null || captureSuppressionDepth > 0)
                return;

            string canonical = StateOwnershipPolicy
                .CanonicalizePlayerGameResParameterKey(rawKey);
            if (StateOwnershipPolicy
                    .ClassifyPlayerGameResParameter(canonical)
                    .Ownership != StateOwnershipKind.LocalConfiguration)
                return;

            if (!TryCaptureVector(source, out GameResVectorSnapshot vector))
                return;

            lock (Sync)
            {
                try
                {
                    StorePin pin = CreatePin(source, canCapture);
                    EnsureLoaded(pin);
                    RequireCurrent(pin);
                    if (loadState == StoreLoadState.Corrupt ||
                        !vector.IsUnchanged())
                        return;

                    StoreRecord candidate = CloneRecord(Values,
                        showBodyPartsState);
                    if (!vector.TryGetValue(canonical, out float value))
                    {
                        throw new InvalidDataException(
                            "A successful local preference mutation has no exact raw vector value.");
                    }
                    ValidateValue(canonical, value);
                    if (string.Equals(canonical, ShowBodyPartsKey,
                            StringComparison.Ordinal))
                    {
                        candidate.ShowBodyParts = ShowBodyPartsState.Present;
                    }
                    candidate.Values[canonical] = value;
                    SaveRecord(pin, candidate, vector.IsUnchanged);
                    CommitRecord(candidate, pin.Path);
                }
                catch (Exception ex)
                {
                    CoopMod.Logger.LogWarning(
                        $"[LocalPlayerConfig] Mutation was not persisted " +
                        $"('{BoundedKey(rawKey)}'): {ex.Message}");
                }
            }
        }

        public static void CaptureMutation(GameRes source, string rawKey)
        {
            if (source == null ||
                !CharacterActorScope.TryGetCurrent(
                    out SteamIdCharacterHandle actor,
                    out CharacterHandleFailure failure) ||
                failure != CharacterHandleFailure.None)
                return;

            MainGame game = MainGame.me;
            WorldGameObject player = game?.player;
            Item data = player?.data;
            GameSave save = game?.save;
            ulong session = SteamIdCharacterResolver.SessionGeneration;
            Func<bool> current = () =>
                ReferenceEquals(game, MainGame.me) &&
                ReferenceEquals(game?.player, player) &&
                ReferenceEquals(player?.data, data) &&
                ReferenceEquals(game?.save, save) &&
                ReferenceEquals(data?.GetParams(), source) &&
                SteamIdCharacterResolver.IsSessionActive &&
                SteamIdCharacterResolver.SessionGeneration == session &&
                CharacterActorScope.IsCurrentActor(actor);
            CaptureMutation(source, rawKey, current);
        }

        public static void CaptureClear(GameRes source, Func<bool> canCapture)
        {
            CaptureMutationBatch(source, null, true, canCapture);
        }

        public static void CaptureMutationBatch(GameRes source,
            IEnumerable<string> rawKeys, bool captureAllLocalKeys,
            Func<bool> canCapture)
        {
            if (source == null || captureSuppressionDepth > 0 ||
                !TryCaptureVector(source, out GameResVectorSnapshot vector))
                return;

            lock (Sync)
            {
                try
                {
                    StorePin pin = CreatePin(source, canCapture);
                    EnsureLoaded(pin);
                    RequireCurrent(pin);
                    if (loadState == StoreLoadState.Corrupt ||
                        !vector.IsUnchanged())
                        return;

                    StoreRecord candidate;
                    if (captureAllLocalKeys)
                    {
                        candidate = CaptureAll(vector);
                    }
                    else
                    {
                        var changedKeys = new HashSet<string>(
                            StringComparer.Ordinal);
                        if (rawKeys != null)
                        {
                            foreach (string rawKey in rawKeys)
                            {
                                string canonical = StateOwnershipPolicy
                                    .CanonicalizePlayerGameResParameterKey(rawKey);
                                if (StateOwnershipPolicy
                                        .ClassifyPlayerGameResParameter(canonical)
                                        .Ownership ==
                                    StateOwnershipKind.LocalConfiguration)
                                    changedKeys.Add(canonical);
                            }
                        }
                        if (changedKeys.Count == 0)
                            return;

                        candidate = CloneRecord(Values,
                            showBodyPartsState);
                        foreach (string canonical in changedKeys)
                        {
                            // A key disappearing without an actual Clear is
                            // not enough evidence to resolve pending absence.
                            if (!vector.TryGetValue(canonical, out float value))
                                continue;
                            ValidateValue(canonical, value);
                            candidate.Values[canonical] = value;
                            if (string.Equals(canonical, ShowBodyPartsKey,
                                    StringComparison.Ordinal))
                                candidate.ShowBodyParts = ShowBodyPartsState.Present;
                        }
                        ValidateRecord(candidate);
                    }
                    SaveRecord(pin, candidate, vector.IsUnchanged);
                    CommitRecord(candidate, pin.Path);
                }
                catch (Exception ex)
                {
                    CoopMod.Logger.LogWarning(
                        $"[LocalPlayerConfig] Local configuration changes " +
                        $"were not persisted: {ex.Message}");
                }
            }
        }

        private sealed class StoreRecord
        {
            internal readonly Dictionary<string, float> Values =
                new Dictionary<string, float>(StringComparer.Ordinal);
            internal ShowBodyPartsState ShowBodyParts =
                ShowBodyPartsState.Unmigrated;
        }

        private static StoreRecord CloneRecord(
            IDictionary<string, float> source,
            ShowBodyPartsState showState)
        {
            var clone = new StoreRecord { ShowBodyParts = showState };
            if (source != null)
            {
                foreach (KeyValuePair<string, float> pair in source)
                    clone.Values.Add(pair.Key, pair.Value);
            }
            return clone;
        }

        private static void CommitRecord(StoreRecord record, string path)
        {
            Values.Clear();
            foreach (KeyValuePair<string, float> pair in record.Values)
                Values.Add(pair.Key, pair.Value);
            showBodyPartsState = record.ShowBodyParts;
            loadedPath = path;
            loadState = StoreLoadState.Valid;
            loaded = true;
        }

        private static StorePin CreatePin(GameRes source, Func<bool> isCurrent)
        {
            if (source == null || isCurrent == null || !isCurrent())
                throw new InvalidOperationException(
                    "The local preference attempt has no current source authority.");

            string root = Paths.ConfigPath;
            bool steamInitialized = SteamManager.Initialized;
            bool sessionActive = SteamIdCharacterResolver.IsSessionActive;
            ulong sessionGeneration = SteamIdCharacterResolver.SessionGeneration;
            ulong accountId = 0UL;
            SteamIdCharacterHandle localHandle = null;
            if (sessionActive)
            {
                if (!steamInitialized ||
                    !SteamIdCharacterResolver.TryResolveLocal(
                        out localHandle,
                        out CharacterHandleFailure failure) ||
                    failure != CharacterHandleFailure.None)
                {
                    throw new InvalidOperationException(
                        "The local Steam actor could not be pinned.");
                }
                accountId = localHandle.SteamId;
            }
            else if (steamInitialized)
            {
                accountId = SteamUser.GetSteamID().m_SteamID;
            }

            var pin = new StorePin
            {
                Source = source,
                IsCurrentCallback = isCurrent,
                ConfigRoot = root,
                SteamInitialized = steamInitialized,
                AccountId = accountId,
                SessionActive = sessionActive,
                SessionGeneration = sessionGeneration,
                LocalHandle = localHandle
            };
            string identity = steamInitialized ? accountId.ToString() : "machine";
            pin.Path = Path.Combine(root,
                FilePrefix + "_" + identity + ".bin");
            RequireCurrent(pin);
            return pin;
        }

        private static void RequireCurrent(StorePin pin)
        {
            if (pin == null || !pin.IsCurrent())
                throw new InvalidOperationException(
                    "The local preference source, account, path, actor, or session changed.");
        }

        private static void RequireCurrent(StorePin pin,
            Func<bool> sourceStillCurrent)
        {
            RequireCurrent(pin);
            if (sourceStillCurrent == null || !sourceStillCurrent())
                throw new InvalidOperationException(
                    "The local preference source vector changed during persistence.");
            RequireCurrent(pin);
        }

        private static void EnsureLoaded(StorePin pin)
        {
            RequireCurrent(pin);
            if (loaded && string.Equals(pin.Path, loadedPath,
                    StringComparison.Ordinal))
                return;

            if (string.IsNullOrEmpty(pin.Path) || string.IsNullOrEmpty(pin.ConfigRoot))
                throw new InvalidOperationException(
                    "Local configuration path is unavailable.");

            Directory.CreateDirectory(pin.ConfigRoot);
            RequireCurrent(pin);
            if (loaded && string.Equals(pin.Path, loadedPath,
                    StringComparison.Ordinal))
                return;

            // Keep a generation observer alive from before candidate parsing
            // through the in-memory commit and deferred notifications. Nested
            // saves can then retire this load's candidate even after their own
            // SaveRecord calls return.
            long loadGeneration = BeginStoreWrite(pin.Path);
            try
            {
                long candidateGeneration = loadGeneration;
                StoreLoadState candidateState = StoreLoadState.Missing;
                StoreRecord candidate = new StoreRecord();
                bool recoveredFromBackup = false;
                bool recoveredFromTemporary = false;
                bool migratedFromMachine = false;
                var deferredWarnings = new List<string>();

                if (TryLoad(pin.Path, out StoreRecord primary,
                        deferredWarnings))
                {
                    candidate = primary;
                    candidateState = StoreLoadState.Valid;
                }
                else
                {
                    string backupPath = pin.Path + ".backup";
                    string temporaryPath = pin.Path + ".new";
                    if (TryLoad(backupPath, out StoreRecord backup,
                            deferredWarnings))
                    {
                        candidate = backup;
                        candidateState = StoreLoadState.Valid;
                        recoveredFromBackup = true;
                    }
                    else if (TryLoad(temporaryPath,
                            out StoreRecord temporary, deferredWarnings))
                    {
                        candidate = temporary;
                        candidateState = StoreLoadState.Valid;
                        recoveredFromTemporary = true;
                    }
                    else if (File.Exists(pin.Path) || File.Exists(backupPath) ||
                             File.Exists(temporaryPath))
                    {
                        candidateState = StoreLoadState.Corrupt;
                    }
                    else if (TryMigrateMachineStore(pin, loadGeneration,
                            out StoreRecord migrated,
                            out long migrationGeneration, deferredWarnings))
                    {
                        candidate = migrated;
                        candidateState = StoreLoadState.Valid;
                        migratedFromMachine = true;
                        candidateGeneration = migrationGeneration;
                    }
                }

                // Bind the candidate to the generation captured before any
                // callback-capable migration check. A successful migration
                // may advance it only by returning its exact own receipt.
                bool expectedPrimaryExists = false;
                byte[] expectedPrimary = null;
                bool primarySnapshotReadable = TryCaptureLoadPrimary(
                    pin.Path, out expectedPrimaryExists, out expectedPrimary);
                RequireCurrentAtGeneration(pin, candidateGeneration);
                if (GetStoreGeneration(pin.Path) != candidateGeneration ||
                    (primarySnapshotReadable &&
                     !FileMatches(pin.Path, expectedPrimaryExists,
                         expectedPrimary)))
                    throw new InvalidOperationException(
                        "A newer same-path local preference write superseded store loading.");

                Values.Clear();
                foreach (KeyValuePair<string, float> pair in candidate.Values)
                    Values.Add(pair.Key, pair.Value);
                showBodyPartsState = candidate.ShowBodyParts;
                loadedPath = pin.Path;
                loadState = candidateState;
                loaded = true;

                // Notify only after the load candidate is committed. Logger
                // listeners may capture a newer same-path value; no stale
                // local candidate is assigned after these callbacks.
                foreach (string warning in deferredWarnings)
                    CoopMod.Logger.LogWarning(warning);
                if (recoveredFromBackup)
                    CoopMod.Logger.LogWarning(
                        "[LocalPlayerConfig] Recovered local preferences from backup");
                if (recoveredFromTemporary)
                    CoopMod.Logger.LogWarning(
                        "[LocalPlayerConfig] Recovered interrupted local preferences write");
                if (migratedFromMachine)
                    CoopMod.Logger.LogInfo(
                        "[LocalPlayerConfig] Migrated pre-Steam local preferences to the active account");
            }
            finally
            {
                EndStoreWrite(pin.Path);
            }
        }

        private static bool TryMigrateMachineStore(StorePin pin,
            long expectedGeneration, out StoreRecord migrated,
            out long committedGeneration, List<string> deferredWarnings)
        {
            migrated = null;
            committedGeneration = expectedGeneration;
            if (!pin.SteamInitialized)
                return false;

            RequireCurrentAtGeneration(pin, expectedGeneration);

            string machinePath = Path.Combine(pin.ConfigRoot,
                FilePrefix + "_machine.bin");
            if (string.Equals(pin.Path, machinePath, StringComparison.Ordinal))
                return false;

            string sourcePath = null;
            byte[] sourceSnapshot = null;
            string[] candidates =
            {
                machinePath,
                machinePath + ".backup",
                machinePath + ".new"
            };
            for (int index = 0; index < candidates.Length; index++)
            {
                string candidatePath = candidates[index];
                if (!File.Exists(candidatePath))
                    continue;
                try
                {
                    byte[] candidateBytes = ReadBoundedFile(candidatePath);
                    if (candidateBytes == null ||
                        !TryReadRecord(candidateBytes, out StoreRecord candidate))
                        continue;
                    sourcePath = candidatePath;
                    sourceSnapshot = candidateBytes;
                    migrated = candidate;
                    break;
                }
                catch (Exception ex)
                {
                    deferredWarnings?.Add(
                        $"[LocalPlayerConfig] Could not read " +
                        $"'{Path.GetFileName(candidatePath)}' for account migration: {ex.Message}");
                }
            }

            if (string.IsNullOrEmpty(sourcePath))
                return false;

            RequireCurrentAtGeneration(pin, expectedGeneration);
            Func<bool> sourceStillCurrent = () =>
                IsSourceSnapshotCurrent(pin, sourcePath, sourceSnapshot);
            bool sourceMatches = sourceStillCurrent();
            RequireStoreGeneration(pin.Path, expectedGeneration);
            if (!sourceMatches)
                throw new InvalidOperationException(
                    "The machine preference source changed during account migration.");
            committedGeneration = SaveRecord(pin, migrated,
                sourceStillCurrent, expectedGeneration);
            return true;
        }

        private static bool IsSourceSnapshotCurrent(StorePin pin,
            string sourcePath, byte[] expected)
        {
            try
            {
                if (pin == null || string.IsNullOrEmpty(sourcePath) ||
                    expected == null || !pin.IsCurrent())
                    return false;
                byte[] current = ReadBoundedFile(sourcePath);
                return ByteArraysEqual(expected, current) && pin.IsCurrent();
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool TryCaptureLoadPrimary(string path,
            out bool exists, out byte[] bytes)
        {
            exists = File.Exists(path);
            bytes = null;
            if (!exists)
                return true;
            try
            {
                bytes = ReadBoundedFile(path);
                return bytes != null;
            }
            catch (Exception)
            {
                // A corrupt or oversized primary can still be recovered from
                // a valid backup. The active generation remains authoritative
                // for nested same-path writers in that case.
                return false;
            }
        }

        private static bool ByteArraysEqual(byte[] left, byte[] right)
        {
            if (ReferenceEquals(left, right))
                return true;
            if (left == null || right == null || left.Length != right.Length)
                return false;
            for (int index = 0; index < left.Length; index++)
            {
                if (left[index] != right[index])
                    return false;
            }
            return true;
        }

        private static bool TryCaptureVector(GameRes bag,
            out GameResVectorSnapshot snapshot)
        {
            snapshot = null;
            if (bag == null || GameResTypesField == null ||
                GameResValuesField == null)
                return false;

            try
            {
                var types = GameResTypesField.GetValue(bag) as List<string>;
                var values = GameResValuesField.GetValue(bag) as List<float>;
                if (types == null || values == null ||
                    types.Count != values.Count)
                    return false;

                var rawTypes = types.ToArray();
                var rawValues = values.ToArray();
                var scalars = new float[GameResScalarFields.Length];
                for (int index = 0; index < GameResScalarFields.Length; index++)
                {
                    if (GameResScalarFields[index] == null)
                        return false;
                    scalars[index] =
                        (float)GameResScalarFields[index].GetValue(bag);
                }

                var indexes = new Dictionary<string, int>(StringComparer.Ordinal);
                for (int index = 0; index < rawTypes.Length; index++)
                {
                    string raw = rawTypes[index];
                    if (string.IsNullOrEmpty(raw) ||
                        !string.Equals(raw, raw.Trim(), StringComparison.Ordinal) ||
                        raw.Length > StateOwnershipPolicy.MaxReplicatedKeyLength ||
                        float.IsNaN(rawValues[index]) ||
                        float.IsInfinity(rawValues[index]))
                        return false;

                    string canonical = StateOwnershipPolicy
                        .CanonicalizePlayerGameResParameterKey(raw);
                    if (string.IsNullOrEmpty(canonical) ||
                        indexes.ContainsKey(canonical))
                        return false;
                    indexes.Add(canonical, index);
                }

                snapshot = new GameResVectorSnapshot
                {
                    Bag = bag,
                    Types = types,
                    Values = values,
                    OriginalTypes = rawTypes,
                    OriginalValues = rawValues,
                    OriginalScalars = scalars,
                    IndexByCanonicalKey = indexes
                };
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static StoreRecord CaptureAll(GameResVectorSnapshot source)
        {
            if (source == null || !source.IsUnchanged())
                throw new InvalidDataException(
                    "The trusted local GameRes vector is malformed or changed.");

            var captured = new StoreRecord();
            bool hasShowBodyParts = source.TryGetValue(
                ShowBodyPartsKey, out float showBodyPartsValue);
            for (int index = 0; index < source.OriginalTypes.Length; index++)
            {
                string raw = source.OriginalTypes[index];
                string canonical = StateOwnershipPolicy
                    .CanonicalizePlayerGameResParameterKey(raw);
                if (StateOwnershipPolicy
                        .ClassifyPlayerGameResParameter(canonical)
                        .Ownership != StateOwnershipKind.LocalConfiguration)
                    continue;
                float value = source.OriginalValues[index];
                ValidateValue(canonical, value);
                if (!string.Equals(canonical, ShowBodyPartsKey,
                        StringComparison.Ordinal))
                    captured.Values.Add(canonical, value);
            }

            string[] known = StateOwnershipPolicy
                .GetKnownLocalConfigurationPlayerGameResParameterKeys();
            for (int index = 0; index < known.Length; index++)
            {
                string canonical = StateOwnershipPolicy
                    .CanonicalizePlayerGameResParameterKey(known[index]);
                if (string.Equals(canonical, ShowBodyPartsKey,
                        StringComparison.Ordinal) ||
                    captured.Values.ContainsKey(canonical))
                    continue;
                captured.Values.Add(canonical,
                    source.TryGetValue(canonical, out float existing) ? existing : 0f);
            }

            if (hasShowBodyParts)
            {
                ValidateValue(ShowBodyPartsKey, showBodyPartsValue);
                captured.Values[ShowBodyPartsKey] = showBodyPartsValue;
                captured.ShowBodyParts = ShowBodyPartsState.Present;
            }
            else
            {
                captured.ShowBodyParts = ShowBodyPartsState.IntentionallyAbsent;
            }

            ValidateRecord(captured);
            return captured;
        }

        private static void CaptureShowBodyParts(
            GameResVectorSnapshot source,
            StoreRecord candidate)
        {
            if (source == null || candidate == null || !source.IsUnchanged())
                throw new InvalidDataException(
                    "The trusted local GameRes vector changed during migration.");

            if (source.TryGetValue(ShowBodyPartsKey, out float value))
            {
                ValidateValue(ShowBodyPartsKey, value);
                candidate.Values[ShowBodyPartsKey] = value;
                candidate.ShowBodyParts = ShowBodyPartsState.Present;
            }
            else
            {
                candidate.Values.Remove(ShowBodyPartsKey);
                candidate.ShowBodyParts = ShowBodyPartsState.IntentionallyAbsent;
            }
            ValidateRecord(candidate);
        }

        private static void ReplaceTargetFromStore(GameRes target,
            GameResVectorSnapshot vector, Dictionary<string, float> values,
            ShowBodyPartsState showState, StorePin pin)
        {
            RequireCurrent(pin);
            if (target == null || !ReferenceEquals(target, vector.Bag) ||
                !vector.IsUnchanged())
                throw new InvalidOperationException(
                    "The prepared local-device GameRes vector is no longer current.");

            var installValues = BuildInstallValues(values, showState);
            List<string> unrelatedTypes = vector.CopyUnrelatedTypes();
            List<float> unrelatedValues = vector.CopyUnrelatedValues();
            if (unrelatedTypes.Count != unrelatedValues.Count)
                throw new InvalidDataException("The local-device vector is not aligned.");

            var expectedTypes = new List<string>(unrelatedTypes);
            var expectedValues = new List<float>(unrelatedValues);
            captureSuppressionDepth++;
            try
            {
                RequireCurrent(pin);
                if (!vector.IsUnchanged())
                    throw new InvalidOperationException(
                        "The prepared local-device vector changed before mutation.");

                vector.Types.Capacity = Math.Max(vector.Types.Capacity,
                    unrelatedTypes.Count + installValues.Count);
                vector.Values.Capacity = Math.Max(vector.Values.Capacity,
                    unrelatedValues.Count + installValues.Count);
                vector.Types.Clear();
                vector.Values.Clear();
                for (int index = 0; index < unrelatedTypes.Count; index++)
                {
                    vector.Types.Add(unrelatedTypes[index]);
                    vector.Values.Add(unrelatedValues[index]);
                }
                if (!vector.Matches(expectedTypes, expectedValues))
                    throw new InvalidDataException(
                        "Unrelated GameRes rows changed while local aliases were removed.");

                for (int index = 0; index < installValues.Count; index++)
                {
                    RequireCurrent(pin);
                    if (!vector.Matches(expectedTypes, expectedValues))
                        throw new InvalidOperationException(
                            "The prepared local-device vector changed during installation.");

                    KeyValuePair<string, float> pair = installValues[index];
                    ValidateValue(pair.Key, pair.Value);
                    target.Set(pair.Key, pair.Value);
                    expectedTypes.Add(pair.Key);
                    expectedValues.Add(pair.Value);
                    RequireCurrent(pin);
                    if (!vector.Matches(expectedTypes, expectedValues))
                        throw new InvalidDataException(
                            "The local-device preference failed exact vector readback.");
                }

                RequireCurrent(pin);
                if (!vector.Matches(expectedTypes, expectedValues))
                    throw new InvalidDataException(
                        "The local-device preference vector changed after installation.");
            }
            finally
            {
                captureSuppressionDepth--;
            }
        }

        private static List<KeyValuePair<string, float>> BuildInstallValues(
            IDictionary<string, float> values, ShowBodyPartsState showState)
        {
            var merged = new Dictionary<string, float>(StringComparer.Ordinal);
            if (values != null)
            {
                foreach (KeyValuePair<string, float> pair in values)
                {
                    if (string.Equals(pair.Key, ShowBodyPartsKey,
                            StringComparison.Ordinal) &&
                        showState != ShowBodyPartsState.Present)
                        continue;
                    merged.Add(pair.Key, pair.Value);
                }
            }

            string[] known = StateOwnershipPolicy
                .GetKnownLocalConfigurationPlayerGameResParameterKeys();
            for (int index = 0; index < known.Length; index++)
            {
                string canonical = StateOwnershipPolicy
                    .CanonicalizePlayerGameResParameterKey(known[index]);
                if (string.Equals(canonical, ShowBodyPartsKey,
                        StringComparison.Ordinal))
                {
                    if (showState == ShowBodyPartsState.Present &&
                        !merged.ContainsKey(canonical) && values != null &&
                        values.TryGetValue(canonical, out float presentValue))
                        merged.Add(canonical, presentValue);
                    continue;
                }
                if (!merged.ContainsKey(canonical))
                    merged.Add(canonical, 0f);
            }

            if (showState == ShowBodyPartsState.Present &&
                (values == null || !values.ContainsKey(ShowBodyPartsKey)))
                throw new InvalidDataException(
                    "The migrated show_q_bparts value is missing from the store.");

            var keys = new List<string>(merged.Keys);
            keys.Sort(StringComparer.Ordinal);
            var result = new List<KeyValuePair<string, float>>(keys.Count);
            for (int index = 0; index < keys.Count; index++)
                result.Add(new KeyValuePair<string, float>(
                    keys[index], merged[keys[index]]));
            return result;
        }

        private static bool TryLoad(string path, out StoreRecord record,
            List<string> deferredWarnings)
        {
            record = null;
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
                return false;

            try
            {
                var info = new FileInfo(path);
                if (info.Length <= 0 || info.Length > MaxStoreBytes)
                    return false;
                return TryReadRecord(File.ReadAllBytes(path), out record);
            }
            catch (Exception ex)
            {
                deferredWarnings?.Add(
                    $"[LocalPlayerConfig] Rejected '{Path.GetFileName(path)}': {ex.Message}");
                return false;
            }
        }

        private static bool TryReadRecord(byte[] bytes, out StoreRecord record)
        {
            record = null;
            if (bytes == null || bytes.Length <= 0 ||
                bytes.Length > MaxStoreBytes)
                return false;

            var loadedRecord = new StoreRecord();
            using (var stream = new MemoryStream(bytes, false))
            using (var reader = new BinaryReader(stream, Encoding.UTF8))
            {
                byte[] magic = reader.ReadBytes(Magic.Length);
                if (magic.Length != Magic.Length)
                    return false;
                for (int index = 0; index < Magic.Length; index++)
                {
                    if (magic[index] != Magic[index])
                        return false;
                }

                int version = reader.ReadInt32();
                if (version != LegacyFormatVersion && version != FormatVersion)
                    return false;
                int count = reader.ReadInt32();
                if (count < 0 || count > MaxValues)
                    return false;
                for (int index = 0; index < count; index++)
                {
                    string rawKey = reader.ReadString();
                    string key = StateOwnershipPolicy
                        .CanonicalizePlayerGameResParameterKey(rawKey);
                    float value = reader.ReadSingle();
                    ValidateValue(key, value);
                    if (loadedRecord.Values.ContainsKey(key))
                        return false;
                    loadedRecord.Values.Add(key, value);
                }

                if (version == LegacyFormatVersion)
                {
                    loadedRecord.ShowBodyParts =
                        loadedRecord.Values.ContainsKey(ShowBodyPartsKey)
                            ? ShowBodyPartsState.Present
                            : ShowBodyPartsState.Unmigrated;
                }
                else
                {
                    byte state = reader.ReadByte();
                    if (state > (byte)ShowBodyPartsState.Present)
                        return false;
                    loadedRecord.ShowBodyParts =
                        (ShowBodyPartsState)state;
                }

                if (stream.Position != stream.Length)
                    return false;
            }

            ValidateRecord(loadedRecord);
            record = loadedRecord;
            return true;
        }

        private static void ValidateRecord(StoreRecord record)
        {
            if (record == null || record.Values.Count > MaxValues ||
                (byte)record.ShowBodyParts > (byte)ShowBodyPartsState.Present)
                throw new InvalidDataException("Invalid local player preference record.");

            foreach (KeyValuePair<string, float> pair in record.Values)
                ValidateValue(pair.Key, pair.Value);

            bool hasShowValue = record.Values.ContainsKey(ShowBodyPartsKey);
            if ((record.ShowBodyParts == ShowBodyPartsState.Present) != hasShowValue)
                throw new InvalidDataException(
                    "The show_q_bparts migration status does not match its value.");
        }

        private static void ValidateValue(string key, float value)
        {
            bool isShowBodyParts = string.Equals(key, ShowBodyPartsKey,
                StringComparison.Ordinal);
            if (string.IsNullOrEmpty(key) ||
                key.Length > StateOwnershipPolicy.MaxReplicatedKeyLength ||
                StateOwnershipPolicy
                    .ClassifyPlayerGameResParameter(key)
                    .Ownership != StateOwnershipKind.LocalConfiguration ||
                float.IsNaN(value) || float.IsInfinity(value) ||
                (!isShowBodyParts &&
                 (value < -MaxValueMagnitude || value > MaxValueMagnitude)))
            {
                throw new InvalidDataException("Invalid local player preference.");
            }
        }

        internal static bool IsValidPreparedInstallValue(string key, float value)
        {
            try
            {
                ValidateValue(StateOwnershipPolicy
                    .CanonicalizePlayerGameResParameterKey(key), value);
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private sealed class DiskSnapshot
        {
            internal bool PrimaryExists;
            internal byte[] Primary;
            internal bool BackupExists;
            internal byte[] Backup;
            internal bool TemporaryExists;
            internal byte[] Temporary;
        }

        private static long SaveRecord(StorePin pin, StoreRecord record,
            Func<bool> sourceStillCurrent,
            long? expectedStartingGeneration = null)
        {
            if (pin == null || string.IsNullOrEmpty(pin.Path))
                throw new InvalidOperationException(
                    "Local configuration path is unavailable.");
            ValidateRecord(record);
            if (expectedStartingGeneration.HasValue)
                RequireStoreGeneration(pin.Path,
                    expectedStartingGeneration.Value);
            long startingGeneration = BeginStoreWrite(pin.Path);
            try
            {
                if (expectedStartingGeneration.HasValue &&
                    startingGeneration != expectedStartingGeneration.Value)
                    throw new InvalidOperationException(
                        "A newer same-path local preference write superseded this attempt.");
                SaveRecordCore(pin, record, sourceStillCurrent,
                    startingGeneration);
                long committedGeneration = startingGeneration + 1L;
                if (GetStoreGeneration(pin.Path) != committedGeneration)
                    throw new InvalidOperationException(
                        "The local preference write did not retain its exact commit generation.");
                return committedGeneration;
            }
            finally
            {
                EndStoreWrite(pin.Path);
            }
        }

        private static void SaveRecordCore(StorePin pin, StoreRecord record,
            Func<bool> sourceStillCurrent, long startingGeneration)
        {
            RequireCurrentForSave(pin, sourceStillCurrent,
                startingGeneration);

            // Keep the canonical recovery .new file intact. Each writer gets
            // an exclusive stage file so a failed or nested attempt cannot
            // delete another attempt's recovery bytes.
            string temporaryPath = pin.Path + ".new." +
                Guid.NewGuid().ToString("N");
            string backupPath = pin.Path + ".backup";
            string recoveryTemporaryPath = pin.Path + ".new";
            DiskSnapshot prior = CaptureDiskSnapshot(pin.Path,
                backupPath, recoveryTemporaryPath);
            byte[] candidateBytes = SerializeRecord(record);
            bool stageCreated = false;
            bool primaryWritten = false;
            bool primaryRemoved = false;
            bool backupWritten = false;
            bool publicationCompleted = false;
            try
            {
                Directory.CreateDirectory(pin.ConfigRoot);
                RequireCurrentForSave(pin, sourceStillCurrent,
                    startingGeneration);
                RequireDiskSnapshot(pin.Path, backupPath,
                    recoveryTemporaryPath, prior);

                using (var stream = new FileStream(temporaryPath,
                    FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    4096, FileOptions.SequentialScan))
                {
                    stageCreated = true;
                    stream.Write(candidateBytes, 0, candidateBytes.Length);
                    stream.Flush(true);
                }

                RequireCurrentForSave(pin, sourceStillCurrent,
                    startingGeneration);
                RequireDiskSnapshot(pin.Path, backupPath,
                    recoveryTemporaryPath, prior);
                if (!FileMatches(temporaryPath, true, candidateBytes))
                    throw new IOException(
                        "The staged local preference record changed before publication.");

                if (prior.PrimaryExists)
                {
                    try
                    {
                        File.Replace(temporaryPath, pin.Path, backupPath, true);
                        primaryWritten = true;
                        backupWritten = true;
                    }
                    catch (PlatformNotSupportedException)
                    {
                        ReplaceWithBackupFallback(temporaryPath, backupPath,
                            pin.Path, prior,
                            ref primaryWritten, ref primaryRemoved,
                            ref backupWritten);
                    }
                    catch (IOException)
                    {
                        // Some runtimes complete Replace and still report an
                        // IOException. Recognize that exact publication before
                        // attempting the fallback path.
                        if (FileMatches(pin.Path, true, candidateBytes))
                        {
                            primaryWritten = true;
                            backupWritten = FileMatches(backupPath, true,
                                prior.Primary);
                        }
                        else
                        {
                            ReplaceWithBackupFallback(temporaryPath,
                                backupPath, pin.Path, prior,
                                ref primaryWritten, ref primaryRemoved,
                                ref backupWritten);
                        }
                    }
                }
                else
                {
                    File.Move(temporaryPath, pin.Path);
                    primaryWritten = true;
                }

                stageCreated = false;
                publicationCompleted = true;
                RequireCurrentForSave(pin, sourceStillCurrent,
                    startingGeneration);
                RequirePublishedFootprint(pin.Path, backupPath,
                    recoveryTemporaryPath, prior, candidateBytes);
                if (GetStoreGeneration(pin.Path) != startingGeneration)
                    throw new InvalidOperationException(
                        "A newer same-path local preference write superseded this attempt.");
                AdvanceStoreGeneration(pin.Path, startingGeneration);
            }
            catch
            {
                RestoreOwnedDiskWrites(pin.Path, backupPath,
                    prior, candidateBytes, primaryWritten,
                    primaryRemoved, backupWritten, startingGeneration,
                    publicationCompleted);
                if (stageCreated)
                    DeleteOwnedStage(temporaryPath, candidateBytes);
                throw;
            }
        }

        private static byte[] SerializeRecord(StoreRecord record)
        {
            using (var stream = new MemoryStream())
            using (var writer = new BinaryWriter(stream, Encoding.UTF8))
            {
                var keys = new List<string>(record.Values.Keys);
                keys.Sort(StringComparer.Ordinal);
                writer.Write(Magic);
                writer.Write(FormatVersion);
                writer.Write(keys.Count);
                for (int index = 0; index < keys.Count; index++)
                {
                    writer.Write(keys[index]);
                    writer.Write(record.Values[keys[index]]);
                }
                writer.Write((byte)record.ShowBodyParts);
                writer.Flush();
                return stream.ToArray();
            }
        }

        private static long GetStoreGeneration(string path)
        {
            return StoreGenerations.TryGetValue(path,
                out StoreWriteGeneration generation)
                ? generation.Value
                : 0L;
        }

        private static long BeginStoreWrite(string path)
        {
            if (!StoreGenerations.TryGetValue(path,
                    out StoreWriteGeneration generation))
            {
                generation = new StoreWriteGeneration();
                StoreGenerations.Add(path, generation);
            }
            generation.ActiveWriters++;
            return generation.Value;
        }

        private static void EndStoreWrite(string path)
        {
            if (!StoreGenerations.TryGetValue(path,
                    out StoreWriteGeneration generation))
                return;
            generation.ActiveWriters--;
            if (generation.ActiveWriters <= 0)
                StoreGenerations.Remove(path);
        }

        private static void AdvanceStoreGeneration(string path,
            long expectedGeneration)
        {
            long current = GetStoreGeneration(path);
            if (current != expectedGeneration)
                throw new InvalidOperationException(
                    "A newer same-path local preference write superseded this attempt.");
            if (!StoreGenerations.TryGetValue(path,
                    out StoreWriteGeneration generation))
                throw new InvalidOperationException(
                    "The local preference write generation was retired.");
            generation.Value = current + 1L;
        }

        private static void RequireCurrentForSave(StorePin pin,
            Func<bool> sourceStillCurrent, long startingGeneration)
        {
            RequireCurrent(pin, sourceStillCurrent);
            if (GetStoreGeneration(pin.Path) != startingGeneration)
                throw new InvalidOperationException(
                    "A newer same-path local preference write superseded this attempt.");
        }

        private static void RequireCurrentAtGeneration(StorePin pin,
            long expectedGeneration)
        {
            RequireCurrent(pin);
            RequireStoreGeneration(pin.Path, expectedGeneration);
        }

        private static void RequireStoreGeneration(string path,
            long expectedGeneration)
        {
            if (GetStoreGeneration(path) != expectedGeneration)
                throw new InvalidOperationException(
                    "A newer same-path local preference write superseded store loading.");
        }

        private static DiskSnapshot CaptureDiskSnapshot(string primaryPath,
            string backupPath, string temporaryPath)
        {
            return new DiskSnapshot
            {
                PrimaryExists = File.Exists(primaryPath),
                Primary = ReadBoundedFile(primaryPath),
                BackupExists = File.Exists(backupPath),
                Backup = ReadBoundedFile(backupPath),
                TemporaryExists = File.Exists(temporaryPath),
                Temporary = ReadBoundedFile(temporaryPath)
            };
        }

        private static void RequireDiskSnapshot(string primaryPath,
            string backupPath, string temporaryPath, DiskSnapshot snapshot)
        {
            if (snapshot == null ||
                !FileMatches(primaryPath, snapshot.PrimaryExists,
                    snapshot.Primary) ||
                !FileMatches(backupPath, snapshot.BackupExists,
                    snapshot.Backup) ||
                !FileMatches(temporaryPath, snapshot.TemporaryExists,
                    snapshot.Temporary))
                throw new IOException(
                    "A local preference recovery file changed during publication.");
        }

        private static void RequirePublishedFootprint(string primaryPath,
            string backupPath, string temporaryPath, DiskSnapshot prior,
            byte[] candidateBytes)
        {
            if (prior == null ||
                !FileMatches(primaryPath, true, candidateBytes) ||
                !FileMatches(backupPath,
                    prior.PrimaryExists ? true : prior.BackupExists,
                    prior.PrimaryExists ? prior.Primary : prior.Backup) ||
                !FileMatches(temporaryPath, prior.TemporaryExists,
                    prior.Temporary))
                throw new IOException(
                    "The published local preference record was superseded.");
        }

        private static bool FileMatches(string path, bool expectedExists,
            byte[] expectedBytes)
        {
            try
            {
                bool exists = File.Exists(path);
                if (exists != expectedExists)
                    return false;
                if (!exists)
                    return true;
                if (expectedBytes == null)
                    return false;
                byte[] actual = File.ReadAllBytes(path);
                return ByteArraysEqual(expectedBytes, actual);
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static byte[] ReadBoundedFile(string path)
        {
            if (!File.Exists(path))
                return null;
            var info = new FileInfo(path);
            if (info.Length > MaxStoreBytes)
                throw new InvalidDataException(
                    "A local preference recovery file is too large to preserve safely.");
            return File.ReadAllBytes(path);
        }

        private static void RestoreOwnedDiskWrites(string primaryPath,
            string backupPath, DiskSnapshot snapshot,
            byte[] candidateBytes, bool primaryWritten,
            bool primaryRemoved, bool backupWritten,
            long startingGeneration, bool publicationCompleted)
        {
            if (snapshot == null)
                return;
            try
            {
                // A nested same-path SaveRecord may have published and
                // committed a successor while the outer callback was running.
                // Its generation retires the outer operation's rollback
                // authority even when its bytes happen to equal ours.
                if (publicationCompleted &&
                    GetStoreGeneration(primaryPath) != startingGeneration)
                    return;

                if (primaryWritten &&
                    FileMatches(primaryPath, true, candidateBytes))
                    RestoreFile(primaryPath, snapshot.PrimaryExists,
                        snapshot.Primary);
                else if (primaryRemoved && !File.Exists(primaryPath))
                    RestoreFile(primaryPath, snapshot.PrimaryExists,
                        snapshot.Primary);

                if (backupWritten && snapshot.PrimaryExists &&
                    FileMatches(backupPath, true, snapshot.Primary))
                    RestoreFile(backupPath, snapshot.BackupExists,
                        snapshot.Backup);
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogError(
                    $"[LocalPlayerConfig] Could not restore the prior disk record: {ex.Message}");
            }
        }

        private static void RestoreFile(string path, bool existed, byte[] bytes)
        {
            if (!existed)
            {
                if (File.Exists(path))
                    File.Delete(path);
                return;
            }
            if (bytes == null)
                throw new InvalidDataException("A prior local preference file was not captured.");
            string restore = path + ".restore." +
                Guid.NewGuid().ToString("N");
            try
            {
                using (var stream = new FileStream(restore,
                    FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush(true);
                }
                if (File.Exists(path))
                    File.Replace(restore, path, null, true);
                else
                    File.Move(restore, path);
            }
            finally
            {
                if (File.Exists(restore))
                    File.Delete(restore);
            }
        }

        private static void ReplaceWithBackupFallback(string temporaryPath,
            string backupPath, string primaryPath, DiskSnapshot prior,
            ref bool primaryWritten,
            ref bool primaryRemoved, ref bool backupWritten)
        {
            if (!FileMatches(primaryPath, prior.PrimaryExists,
                    prior.Primary) ||
                !FileMatches(backupPath, prior.BackupExists,
                    prior.Backup))
                throw new IOException(
                    "A local preference file changed before fallback publication.");
            File.Copy(primaryPath, backupPath, true);
            backupWritten = true;
            File.Delete(primaryPath);
            primaryRemoved = true;
            File.Move(temporaryPath, primaryPath);
            primaryWritten = true;
            primaryRemoved = false;
        }

        private static void DeleteOwnedStage(string path, byte[] bytes)
        {
            try
            {
                if (FileMatches(path, true, bytes))
                    File.Delete(path);
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    $"[LocalPlayerConfig] Could not remove its staged record: {ex.Message}");
            }
        }

        private static bool SameFloatBits(float left, float right)
        {
            return BitConverter.ToInt32(BitConverter.GetBytes(left), 0) ==
                BitConverter.ToInt32(BitConverter.GetBytes(right), 0);
        }

        private static string BoundedKey(string key)
        {
            string value = key ?? string.Empty;
            return value.Length <= StateOwnershipPolicy.MaxDiagnosticKeyLength
                ? value
                : value.Substring(0,
                    StateOwnershipPolicy.MaxDiagnosticKeyLength);
        }
    }
}
