using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Serialization;
using System.Threading;
using HarmonyLib;
using AssemblyAttributes = Mono.Cecil.AssemblyAttributes;
using AssemblyNameReference = Mono.Cecil.AssemblyNameReference;
using FieldDefinition = Mono.Cecil.FieldDefinition;
using ModuleDefinition = Mono.Cecil.ModuleDefinition;
using TypeDefinition = Mono.Cecil.TypeDefinition;
using TypeReference = Mono.Cecil.TypeReference;
using TypeSpecification = Mono.Cecil.TypeSpecification;
using GraveyardKeeperCoop.Multiplayer.Ownership;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Opaque, content-only evidence for the native fresh personal record. The
    /// owned Item stays private: this object is not a profile, enrollment,
    /// install, or transport receipt. A later adapter must bind it to genuine
    /// authenticated prepare custody before reading or publishing that record.
    /// </summary>
    internal sealed partial class NativeFreshPersonalStateSource : IDisposable
    {
        private readonly Item item;
        private readonly GameRes parameters;
        private readonly List<string> parameterTypes;
        private readonly List<float> parameterValues;
        private readonly NativeFreshPersonalStateProducer.CatalogSnapshot catalog;
        private readonly NativeFreshPersonalStateProducer.FreshKernelAdmission admission;
        private readonly string[] sinNames;
        private readonly float gameVersion;
        private readonly int gameVersionBits;
        private readonly string[] defaultToolbar;

        internal string ItemId => "inventory";
        internal int ItemValue => 1;
        internal bool ItemIsUnique => false;
        internal float Health => 100f;
        internal float Money => 0f;
        internal float Progress => 0f;
        internal float Durability => 1f;
        internal int MaximumHealth => 100;
        internal int MaximumEnergy => 100;
        internal int MaximumSanity => 100;
        internal int PrimaryInventoryCount => 0;
        internal int SecondaryInventoryCount => 0;
        internal int BuffCount => 0;
        internal int UnlockedPerkCount => 0;
        internal int ToolbarSlotCount => defaultToolbar.Length;
        internal float GameVersion => gameVersion;
        internal int GameVersionBits => gameVersionBits;
        internal bool HasInventoryDefinition =>
            !ReferenceEquals(catalog.InventoryDefinition, null);
        internal int InventoryDefinitionType => catalog.InventoryType;
        internal int InventoryBagSizeX => catalog.InventoryBagSizeX;
        internal int InventoryBagSizeY => catalog.InventoryBagSizeY;
        internal bool InventoryDefinitionIsBag =>
            HasInventoryDefinition &&
            catalog.InventoryType == (int)ItemDefinition.ItemType.Bag;
        internal int InventoryConstructorSize => InventoryDefinitionIsBag
            ? checked(catalog.InventoryBagSizeX * catalog.InventoryBagSizeY) : 0;

        internal NativeFreshPersonalStateSource(Item ownedItem, GameRes ownedParameters,
            List<string> keys, List<float> values,
            NativeFreshPersonalStateProducer.CatalogSnapshot admittedCatalog,
            NativeFreshPersonalStateProducer.FreshKernelAdmission admittedKernel,
            string[] admittedSinNames, float version)
        {
            item = ownedItem;
            parameters = ownedParameters;
            parameterTypes = keys;
            parameterValues = values;
            catalog = admittedCatalog;
            admission = admittedKernel;
            sinNames = (string[])admittedSinNames.Clone();
            gameVersion = version;
            gameVersionBits = NativeFreshPersonalStateProducer.FloatBits(version);
            defaultToolbar = new string[4];
        }

        internal bool CopyParameterVectors(out string[] keys, out float[] values)
        {
            keys = null;
            values = null;
            if (!IsStillCurrent() || !admission.ValidateContentBoundary(out _)) return false;
            keys = parameterTypes.ToArray();
            values = parameterValues.ToArray();
            return true;
        }

        internal string[] CopyDefaultToolbar()
        {
            return IsStillCurrent() && admission.ValidateContentBoundary(out _)
                ? (string[])defaultToolbar.Clone() : null;
        }

        /// <summary>
        /// Compares a caller-owned native inventory with this private admitted
        /// fresh recipe without returning the producer's Item or GameRes roots.
        /// The caller must independently bind the candidate to its exact save,
        /// actor, session, and Attempt before and after this callback-free
        /// content check.
        /// </summary>
        internal bool MatchesNativeFreshInventory(Item candidate)
        {
            if (candidate == null || !IsStillCurrent() ||
                !admission.ValidateContentBoundary(out _))
                return false;
            return MatchesNativeFreshInventoryAtCaptureBoundary(candidate) &&
                IsStillCurrent();
        }

        /// <summary>
        /// Callback-free content comparison for the InitPlayersInventory
        /// normal-return boundary. The source was admitted before native
        /// creation; this method reads only exact fields and private recipe
        /// roots so the caller can decide whether to take the raw snapshot
        /// without running a currentness callback first.
        /// </summary>
        internal bool MatchesNativeFreshInventoryAtCaptureBoundary(Item candidate)
        {
            if (!MatchesPrivateRecipeContent() ||
                !MatchesCandidateRecipeContent(candidate)) return false;
            return true;
        }

        private bool MatchesPrivateRecipeContent()
        {
            try
            {
                return item != null && parameters != null && admission?.Fields != null &&
                    HasPrivateParameterVectorRoots() &&
                    ReferenceEquals(NativeFreshPersonalStateProducer.ReadItemParameters(item),
                        parameters) &&
                    NativeFreshPersonalStateProducer.MatchesOwnedRecord(item, parameters,
                        catalog, parameterTypes, parameterValues, sinNames,
                        admission.Fields);
            }
            catch (Exception) { return false; }
        }

        private bool MatchesCandidateRecipeContent(Item candidate)
        {
            if (candidate == null) return false;
            try
            {
                GameRes candidateParameters =
                    NativeFreshPersonalStateProducer.ReadItemParameters(candidate);
                if (candidateParameters == null ||
                    ReferenceEquals(candidate, item) ||
                    ReferenceEquals(candidateParameters, parameters) ||
                    SharesPrivateMutableRoot(candidate, candidateParameters))
                    return false;
                return NativeFreshPersonalStateProducer.MatchesOwnedRecord(candidate,
                    candidateParameters, catalog, parameterTypes,
                    parameterValues, sinNames, admission.Fields);
            }
            catch (Exception) { return false; }
        }

        private bool SharesPrivateMutableRoot(Item candidate,
            GameRes candidateParameters)
        {
            object[] candidateRoots =
            {
                candidate.inventory,
                candidate.secondary_inventory,
                candidate.multiquality_items,
                admission.Fields.ResourceTypes.GetValue(candidateParameters),
                admission.Fields.ResourceValues.GetValue(candidateParameters)
            };
            object[] sourceRoots =
            {
                item.inventory,
                item.secondary_inventory,
                item.multiquality_items,
                parameterTypes,
                parameterValues
            };
            for (int candidateIndex = 0; candidateIndex < candidateRoots.Length;
                candidateIndex++)
                for (int sourceIndex = 0; sourceIndex < sourceRoots.Length;
                    sourceIndex++)
                    if (ReferenceEquals(candidateRoots[candidateIndex],
                        sourceRoots[sourceIndex])) return true;

            object[] candidateExpressions =
            {
                candidate.self_chance,
                candidate.common_chance
            };
            object[] sourceExpressions =
            {
                item.self_chance,
                item.common_chance
            };
            for (int candidateIndex = 0; candidateIndex < candidateExpressions.Length;
                candidateIndex++)
                for (int sourceIndex = 0; sourceIndex < sourceExpressions.Length;
                    sourceIndex++)
                    if (ReferenceEquals(candidateExpressions[candidateIndex],
                        sourceExpressions[sourceIndex])) return true;
            return false;
        }

        internal bool IsStillCurrent()
        {
            try
            {
                if (item == null || parameters == null ||
                    admission == null || !admission.IsQuicklyCurrent() ||
                    !HasPrivateParameterVectorRoots() ||
                    !ReferenceEquals(NativeFreshPersonalStateProducer.ReadItemParameters(item),
                        parameters) ||
                    !NativeFreshPersonalStateProducer.MatchesOwnedRecord(item, parameters,
                        catalog, parameterTypes, parameterValues, sinNames,
                        admission.Fields) ||
                    !NativeFreshPersonalStateProducer.CatalogStillMatches(catalog,
                        admission.Fields) ||
                    NativeFreshPersonalStateProducer.FloatBits(LazyConsts.VERSION) !=
                        gameVersionBits ||
                    !NativeFreshPersonalStateProducer.SinNamesMatch(sinNames))
                    return false;
                return true;
            }
            catch (Exception) { return false; }
        }

        private bool HasPrivateParameterVectorRoots()
        {
            try
            {
                return admission?.Fields?.ResourceTypes != null &&
                    admission.Fields.ResourceValues != null &&
                    ReferenceEquals(admission.Fields.ResourceTypes.GetValue(parameters),
                        parameterTypes) &&
                    ReferenceEquals(admission.Fields.ResourceValues.GetValue(parameters),
                        parameterValues);
            }
            catch (Exception) { return false; }
        }

        public void Dispose()
        {
            admission?.Dispose();
        }
    }

    /// <summary>
    /// Produces one isolated native Item/GameRes kernel matching the personal
    /// portion of the installed fresh-save defaults. It deliberately does not
    /// call InitPlayersInventory, allocate GameSave, query lazy balance getters,
    /// create a balance cache, load resources, log, or construct campaign state.
    /// </summary>
    internal static partial class NativeFreshPersonalStateProducer
    {
        private const int MaximumBalanceBuckets = 512;
        private const int MaximumCatalogEntries = 500000;

        private static int producing;

        internal sealed class CatalogSnapshot
        {
            internal readonly GameBalance Balance;
            internal readonly List<IList> DataLists;
            internal readonly List<Type> Types;
            internal readonly List<Dictionary<string, int>> Caches;
            internal readonly List<ItemDefinition> Items;
            internal readonly IList[] DataListRoots;
            internal readonly Type[] DataTypes;
            internal readonly Dictionary<string, int>[] CacheRoots;
            internal readonly IEqualityComparer<string>[] CacheComparers;
            internal readonly object[][] DataContents;
            internal readonly KeyValuePair<string, int>[][] CacheContents;
            internal readonly ItemDefinition[] ItemDefinitions;
            internal readonly string[] ItemIds;
            internal readonly int[] ItemTypeValues;
            internal readonly int[] BagSizeX;
            internal readonly int[] BagSizeY;
            internal readonly KeyValuePair<string, int>[] ItemCacheEntries;
            internal readonly int ItemTypeIndex;
            internal readonly ItemDefinition InventoryDefinition;
            internal readonly int InventoryType;
            internal readonly int InventoryBagSizeX;
            internal readonly int InventoryBagSizeY;
            internal readonly IntPtr BalanceCachedPtr;

            internal CatalogSnapshot(GameBalance balance, List<IList> dataLists,
                List<Type> types, List<Dictionary<string, int>> caches,
                List<ItemDefinition> items, IList[] dataListRoots, Type[] dataTypes,
                Dictionary<string, int>[] cacheRoots, object[][] dataContents,
                IEqualityComparer<string>[] cacheComparers,
                KeyValuePair<string, int>[][] cacheContents,
                ItemDefinition[] itemDefinitions, string[] itemIds,
                int[] itemTypeValues, int[] bagSizeX, int[] bagSizeY,
                KeyValuePair<string, int>[] itemCacheEntries, int itemTypeIndex,
                ItemDefinition inventoryDefinition, int inventoryType,
                int inventoryBagSizeX, int inventoryBagSizeY, IntPtr balanceCachedPtr)
            {
                Balance = balance;
                DataLists = dataLists;
                Types = types;
                Caches = caches;
                Items = items;
                DataListRoots = dataListRoots;
                DataTypes = dataTypes;
                CacheRoots = cacheRoots;
                CacheComparers = cacheComparers;
                DataContents = dataContents;
                CacheContents = cacheContents;
                ItemDefinitions = itemDefinitions;
                ItemIds = itemIds;
                ItemTypeValues = itemTypeValues;
                BagSizeX = bagSizeX;
                BagSizeY = bagSizeY;
                ItemCacheEntries = itemCacheEntries;
                ItemTypeIndex = itemTypeIndex;
                InventoryDefinition = inventoryDefinition;
                InventoryType = inventoryType;
                InventoryBagSizeX = inventoryBagSizeX;
                InventoryBagSizeY = inventoryBagSizeY;
                BalanceCachedPtr = balanceCachedPtr;
            }
        }

        internal sealed class ProfilePin
        {
            internal readonly MethodBase Method;
            internal readonly string Hash;

            internal ProfilePin(MethodBase method, string hash)
            {
                Method = method;
                Hash = hash;
            }
        }

        /// <summary>
        /// FRESH-only receipt for the already-loaded firstpass image that owns
        /// SmartExpression._exp's runtime field type. The Assembly-CSharp raw
        /// FieldDef is checked before any FieldInfo.FieldType access; this
        /// receipt then pins loaded identity, module MVID, file metadata, and
        /// the installed image hash through later source fences.
        /// </summary>
        internal sealed class FreshFirstPassImageReceipt
        {
            internal readonly Assembly RuntimeAssembly;
            internal readonly string AssemblyIdentity;
            internal readonly string Path;
            internal readonly Guid ModuleVersionId;
            internal readonly long Length;
            internal readonly DateTime LastWriteUtc;
            internal readonly byte[] ContentHash;

            internal FreshFirstPassImageReceipt(Assembly assembly, string path,
                Guid moduleVersionId, long length, DateTime lastWriteUtc,
                byte[] contentHash)
            {
                RuntimeAssembly = assembly;
                AssemblyIdentity = assembly.GetName().FullName;
                Path = path;
                ModuleVersionId = moduleVersionId;
                Length = length;
                LastWriteUtc = lastWriteUtc;
                ContentHash = (byte[])contentHash.Clone();
            }

            internal bool IsIdentityCurrent()
            {
                try
                {
                    Assembly[] loaded = AppDomain.CurrentDomain.GetAssemblies();
                    Assembly exact = null;
                    int matches = 0;
                    for (int index = 0; index < loaded.Length; index++)
                    {
                        Assembly candidate = loaded[index];
                        if (candidate == null || !string.Equals(LoadedAssemblyNames.SimpleName(candidate),
                                "Assembly-CSharp-firstpass", StringComparison.Ordinal))
                            continue;
                        matches++;
                        exact = candidate;
                    }
                    if (matches != 1 || !ReferenceEquals(exact, RuntimeAssembly) ||
                        !string.Equals(exact.GetName().FullName, AssemblyIdentity,
                            StringComparison.Ordinal) ||
                        !string.Equals(System.IO.Path.GetFullPath(exact.Location), Path,
                            StringComparison.Ordinal) ||
                        exact.ManifestModule.ModuleVersionId != ModuleVersionId)
                        return false;

                    var file = new FileInfo(Path);
                    file.Refresh();
                    return file.Exists && file.Length == Length &&
                        file.LastWriteTimeUtc == LastWriteUtc;
                }
                catch (Exception) { return false; }
            }

            internal bool IsContentCurrent()
            {
                if (!IsIdentityCurrent() || !TryHashFile(Path, Length,
                        out byte[] currentHash)) return false;
                if (!BytesEqual(ContentHash, currentHash)) return false;
                var file = new FileInfo(Path);
                file.Refresh();
                return file.Exists && file.Length == Length &&
                    file.LastWriteTimeUtc == LastWriteUtc;
            }
        }

        /// <summary>
        /// Fresh-producer-only evidence. It deliberately does not construct or
        /// expose the broader native-construction executable graph: pinned
        /// setter/constructor bodies are semantic evidence, while only the
        /// finite cold-start closure below may execute for this private record.
        /// The retained passive snapshot binds runtime MethodDef/FieldDef
        /// signatures to the exact admitted images until the source is disposed.
        /// </summary>
        internal sealed class FreshKernelAdmission : IDisposable
        {
            internal readonly Assembly NativeAssembly;
            internal readonly Assembly UnityAssembly;
            internal readonly NativeFields Fields;
            internal readonly ProfilePin[] Pins;
            internal readonly MethodBase[] ActiveMethods;
            internal readonly MethodBase[] TrustedEngineMethods;
            internal readonly NativeBootstrapNativeConstructionMetadataSnapshot Snapshot;
            internal readonly NativeBootstrapNativeConstructionImageAdmissionReceipt Images;
            internal readonly FreshFirstPassImageReceipt FirstPassImage;
            private bool disposed;

            internal FreshKernelAdmission(Assembly nativeAssembly, Assembly unityAssembly,
                NativeFields fields, ProfilePin[] pins, MethodBase[] activeMethods,
                MethodBase[] trustedEngineMethods,
                NativeBootstrapNativeConstructionMetadataSnapshot snapshot,
                FreshFirstPassImageReceipt firstPassImage)
            {
                NativeAssembly = nativeAssembly;
                UnityAssembly = unityAssembly;
                Fields = fields;
                Pins = (ProfilePin[])pins.Clone();
                ActiveMethods = (MethodBase[])activeMethods.Clone();
                TrustedEngineMethods = (MethodBase[])trustedEngineMethods.Clone();
                Snapshot = snapshot;
                Images = snapshot.CreateAdmissionReceipt();
                FirstPassImage = firstPassImage;
            }

            internal bool IsQuicklyCurrent()
            {
                return !disposed && Images.IsLoadedIdentitySetCurrent(out _) &&
                    NativeFreshPersonalStateProducer.ActiveMethodsStillMatch(this,
                        checkBodies: false, checkBackingContent: false, out _);
            }

            internal bool ValidateContentBoundary(out string error)
            {
                error = "fresh native content boundary changed";
                return !disposed && NativeFreshPersonalStateProducer.ActiveMethodsStillMatch(
                    this, checkBodies: true, checkBackingContent: true, out error);
            }

            public void Dispose()
            {
                if (disposed) return;
                disposed = true;
                Snapshot.Dispose();
            }
        }

        internal sealed class NativeFields
        {
            internal FieldInfo BalanceInstance;
            internal FieldInfo BalanceDataLists;
            internal FieldInfo BalanceTypes;
            internal FieldInfo BalanceCaches;
            internal FieldInfo BalanceCacheCreated;
            internal FieldInfo BalanceItems;
            internal FieldInfo UnityCachedPtr;
            internal FieldInfo ItemParameters;
            internal FieldInfo ItemId;
            internal FieldInfo ItemValue;
            internal FieldInfo ItemMinValue;
            internal FieldInfo ItemMaxValue;
            internal FieldInfo ItemLinkedId;
            internal FieldInfo ItemSelfChance;
            internal FieldInfo ItemCommonChance;
            internal FieldInfo ItemChanceGroup;
            internal FieldInfo ItemIsUnique;
            internal FieldInfo ItemMultiqualityItems;
            internal FieldInfo ItemEquippedAs;
            internal FieldInfo ItemDropZoneId;
            internal FieldInfo ItemWorkerUniqueId;
            internal FieldInfo ItemInventory;
            internal FieldInfo ItemSecondaryInventory;
            internal FieldInfo ItemSerializeDepth;
            internal FieldInfo ItemSerializedData;
            internal FieldInfo ItemCachedDropZoneId;
            internal FieldInfo ItemCachedWorldZone;
            internal FieldInfo ItemCachedZoneDurability;
            internal FieldInfo ItemSubName;
            internal FieldInfo ItemDefinitionCache;
            internal FieldInfo ItemDefinitionCacheSet;
            internal FieldInfo ItemDefinitionCacheId;
            internal FieldInfo ResourceTypes;
            internal FieldInfo ResourceValues;
            internal FieldInfo ResourceHealth;
            internal FieldInfo ResourceProgress;
            internal FieldInfo ResourceMoney;
            internal FieldInfo ResourceDurability;
            internal FieldInfo SmartExpressionText;
            internal FieldInfo SmartExpressionParsedExpression;
        }

        internal static bool TryCreate(out NativeFreshPersonalStateSource source,
            out string error)
        {
            source = null;
            error = "fresh personal native source admission is unavailable";
            if (Interlocked.CompareExchange(ref producing, 1, 0) != 0)
            {
                error = "fresh personal native source production is already active";
                return false;
            }
            FreshKernelAdmission kernel = null;
            try
            {
                Assembly nativeAssembly = typeof(Item).Assembly;
                Assembly unityAssembly = typeof(UnityEngine.Object).Assembly;
                if (!TryValidateKernel(nativeAssembly, unityAssembly,
                        out kernel, out error))
                    return false;
                if (!NativeItemStateBoundary.EnsureCoverage(
                        ItemOwnershipContext.SteamIdCharacterState,
                        typeof(Item), typeof(GameRes), out error))
                {
                    error = "native Item/GameRes character ownership field coverage refused";
                    return false;
                }
                if (!TryCreateAdmittedOwnedSource(kernel, out source, out error))
                    return false;
                kernel = null;
                if (!source.IsStillCurrent())
                {
                    source.Dispose();
                    source = null;
                    error = "native fresh personal source changed before evidence was returned";
                    return false;
                }
                error = null;
                return true;
            }
            catch (Exception exception)
            {
                source?.Dispose();
                source = null;
                error = "native fresh personal state could not be admitted safely: " +
                    exception.GetType().FullName;
                return false;
            }
            finally
            {
                kernel?.Dispose();
                Volatile.Write(ref producing, 0);
            }
        }

        // Keep SmartExpression's runtime type references out of TryCreate's
        // JIT-compiled entry body. The outer entry performs passive image and
        // exact loaded-firstpass admission first; only a successful admission
        // can enter this typed materialization helper.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool TryCreateAdmittedOwnedSource(FreshKernelAdmission kernel,
            out NativeFreshPersonalStateSource source, out string error)
        {
            source = null;
            error = "admitted native fresh personal construction is unavailable";
            try
            {
                NativeFields fields = kernel.Fields;
                GameBalance balance = fields.BalanceInstance.GetValue(null) as GameBalance;
                if (ReferenceEquals(balance, null) || balance.GetType() != typeof(GameBalance))
                {
                    error = "the already-loaded GameBalance instance is missing";
                    return false;
                }
                if (!TryReadNonzeroCachedPtr(balance, fields.UnityCachedPtr,
                        out IntPtr cachedPtr) ||
                    !TryCaptureCatalog(balance, cachedPtr, fields,
                        out CatalogSnapshot catalog, out error))
                    return false;

                if (!TryReadSinNames(out string[] sinNames) ||
                    !TryReadGameVersion(out float gameVersion))
                {
                    error = "native fresh-save defaults are unavailable or changed";
                    return false;
                }
                if (!CatalogStillMatches(catalog, fields))
                {
                    error = "active inventory catalog drifted before owned native construction";
                    return false;
                }

                // Reproduce pinned vanilla constructor/setter results without
                // calling their patched callbacks. The native Item/GameRes
                // ownership manifest and full inherited shell layouts were
                // admitted before entering this no-inline typed helper.
                // Constructors are not run; only the finite reviewed cctor
                // closure may perform its native implementation-default writes.
                var item = FormatterServices.GetUninitializedObject(typeof(Item)) as Item;
                var parameters = FormatterServices.GetUninitializedObject(typeof(GameRes)) as GameRes;
                var selfChance = FormatterServices.GetUninitializedObject(
                    typeof(SmartExpression)) as SmartExpression;
                var commonChance = FormatterServices.GetUninitializedObject(
                    typeof(SmartExpression)) as SmartExpression;
                if (item == null || item.GetType() != typeof(Item) ||
                    parameters == null || parameters.GetType() != typeof(GameRes) ||
                    selfChance == null || selfChance.GetType() != typeof(SmartExpression) ||
                    commonChance == null || commonChance.GetType() != typeof(SmartExpression))
                {
                    error = "native uninitialized owned-record allocation returned an unexpected type";
                    return false;
                }

                fields.ItemId.SetValue(item, "inventory");
                fields.ItemValue.SetValue(item, 1);
                fields.ItemMinValue.SetValue(item, null);
                fields.ItemMaxValue.SetValue(item, null);
                fields.ItemLinkedId.SetValue(item, -1);
                fields.ItemSelfChance.SetValue(item, selfChance);
                fields.ItemCommonChance.SetValue(item, commonChance);
                fields.ItemChanceGroup.SetValue(item, -1);
                fields.ItemIsUnique.SetValue(item, false);
                fields.ItemMultiqualityItems.SetValue(item, new List<string>());
                fields.ItemEquippedAs.SetValue(item, Enum.ToObject(
                    fields.ItemEquippedAs.FieldType, 0));
                fields.ItemDropZoneId.SetValue(item, string.Empty);
                fields.ItemWorkerUniqueId.SetValue(item, -1L);
                fields.ItemParameters.SetValue(item, parameters);
                fields.ItemInventory.SetValue(item, new List<Item>());
                fields.ItemSecondaryInventory.SetValue(item, new List<Item>());
                fields.ItemSerializeDepth.SetValue(item, 0);
                fields.ItemSerializedData.SetValue(item, string.Empty);
                fields.ItemCachedDropZoneId.SetValue(item, string.Empty);
                fields.ItemCachedWorldZone.SetValue(item, null);
                fields.ItemCachedZoneDurability.SetValue(item, 1f);
                fields.ItemSubName.SetValue(item, string.Empty);
                fields.ItemDefinitionCache.SetValue(item, catalog.InventoryDefinition);
                fields.ItemDefinitionCacheSet.SetValue(item, true);
                fields.ItemDefinitionCacheId.SetValue(item, "inventory");
                fields.SmartExpressionText.SetValue(selfChance, string.Empty);
                fields.SmartExpressionText.SetValue(commonChance, string.Empty);

                var keys = new List<string>();
                var values = new List<float>();
                fields.ResourceTypes.SetValue(parameters, keys);
                fields.ResourceValues.SetValue(parameters, values);
                fields.ResourceHealth.SetValue(parameters, 100f);
                fields.ResourceProgress.SetValue(parameters, 0f);
                fields.ResourceMoney.SetValue(parameters, 0f);
                fields.ResourceDurability.SetValue(parameters, 1f);
                keys.Add("inventory_size"); values.Add(20f);
                keys.Add("sanity"); values.Add(100f);
                keys.Add("energy"); values.Add(100f);
                for (int index = 1; index < 7; index++)
                {
                    keys.Add(sinNames[index]);
                    values.Add(250f);
                }
                if (!MatchesOwnedRecord(item, parameters, catalog, keys, values,
                        sinNames, fields))
                {
                    error = "owned native fresh record differs from the pinned state-equivalent kernel";
                    return false;
                }

                if (!CatalogStillMatches(catalog, fields) ||
                    !kernel.ValidateContentBoundary(out error))
                {
                    if (string.IsNullOrEmpty(error))
                        error = "native content or active inventory catalog drifted during production";
                    return false;
                }

                var admittedSource = new NativeFreshPersonalStateSource(item, parameters,
                    keys, values, catalog, kernel, sinNames, gameVersion);
                source = admittedSource;
                error = null;
                return true;
            }
            catch (Exception exception)
            {
                source?.Dispose();
                source = null;
                error = "native fresh personal state could not be admitted safely: " +
                    exception.GetType().FullName;
                return false;
            }
        }

        internal static bool TryValidateKernel(Assembly nativeAssembly,
            Assembly unityAssembly, out FreshKernelAdmission admission,
            out string error)
        {
            admission = null;
            error = "native fresh personal metadata is unavailable";
            NativeBootstrapNativeConstructionMetadataSnapshot metadataSnapshot = null;
            try
            {
                if (nativeAssembly == null || unityAssembly == null ||
                    !ReferenceEquals(nativeAssembly, typeof(Item).Assembly) ||
                    !ReferenceEquals(unityAssembly, typeof(UnityEngine.Object).Assembly) ||
                    !NativeBootstrapNativeConstructionMetadataPreflight.TryOpenAndValidate(
                        nativeAssembly, out metadataSnapshot, out error))
                    return false;
                if (!ReferenceEquals(metadataSnapshot.UnityAssembly, unityAssembly))
                {
                    error = "passive metadata linkage did not select the loaded Unity image";
                    return false;
                }
                if (!metadataSnapshot.MatchesImageSha256(nativeAssembly,
                        NativeBootstrapInstalledImageProfiles
                            .NativeAssemblyCSharpSha256) ||
                    !NativeBootstrapInstalledImageProfiles.MatchesUnityCoreImage(
                        metadataSnapshot, unityAssembly))
                {
                    error = "native fresh personal state is not admitted for these installed images";
                    return false;
                }
                if (!TryValidateUnityRuntimeLinks(unityAssembly, out error))
                    return false;
                if (!TryAdmitFirstPassField(metadataSnapshot,
                        out Assembly firstPassAssembly, out int parsedExpressionToken,
                        out FreshFirstPassImageReceipt firstPassImage, out error) ||
                    !TryResolveFields(nativeAssembly, unityAssembly, firstPassAssembly,
                        parsedExpressionToken,
                        out NativeFields fields, out error) ||
                    !TryResolveProfilePins(nativeAssembly, unityAssembly, metadataSnapshot,
                        out ProfilePin[] pins, out error) ||
                    !TryResolveTrustedEngineMethods(unityAssembly, metadataSnapshot,
                        out MethodBase[] trustedEngineMethods, out error))
                    return false;

                MethodBase[] activeMethods = ComposeExecutedMethods(
                    trustedEngineMethods, pins);
                if (activeMethods == null)
                {
                    error = "native fresh active method closure could not be composed";
                    return false;
                }
                if (!ActiveMethodsStillMatch(nativeAssembly, unityAssembly,
                        metadataSnapshot, pins, activeMethods, firstPassImage,
                        checkBodies: true, checkBackingContent: false, out error))
                    return false;
                if (!metadataSnapshot.IsStable(out error) ||
                    !firstPassImage.IsContentCurrent())
                {
                    if (string.IsNullOrEmpty(error))
                        error = "the admitted Assembly-CSharp-firstpass image changed during validation";
                    return false;
                }

                admission = new FreshKernelAdmission(nativeAssembly, unityAssembly,
                    fields, pins, activeMethods, trustedEngineMethods, metadataSnapshot,
                    firstPassImage);
                metadataSnapshot = null;
                error = null;
                return true;
            }
            catch (Exception exception)
            {
                admission?.Dispose();
                admission = null;
                error = "native fresh personal metadata could not be admitted safely: " +
                    exception.GetType().FullName;
                return false;
            }
            finally
            {
                metadataSnapshot?.Dispose();
            }
        }

        /// <summary>
        /// Binds the external SmartExpression._exp field signature to the exact
        /// firstpass image before any runtime FieldInfo.FieldType query. This is
        /// a fresh-producer-only admission and does not enlarge the shared
        /// native-construction metadata graph.
        /// </summary>
        private static bool TryAdmitFirstPassField(
            NativeBootstrapNativeConstructionMetadataSnapshot metadataSnapshot,
            out Assembly runtimeAssembly, out int fieldToken,
            out FreshFirstPassImageReceipt receipt, out string error)
        {
            runtimeAssembly = null;
            fieldToken = 0;
            receipt = null;
            error = "SmartExpression._exp firstpass linkage is unavailable";
            if (metadataSnapshot == null || metadataSnapshot.NativeModule == null)
                return false;

            TypeDefinition declaringType = metadataSnapshot.NativeModule.GetType(
                "SmartExpression");
            if (declaringType == null) return false;
            FieldDefinition rawField = null;
            int fieldCount = 0;
            for (int index = 0; index < declaringType.Fields.Count; index++)
            {
                FieldDefinition candidate = declaringType.Fields[index];
                if (!string.Equals(candidate.Name, "_exp", StringComparison.Ordinal))
                    continue;
                rawField = candidate;
                fieldCount++;
            }
            if (fieldCount != 1 || rawField == null ||
                rawField.Attributes != (Mono.Cecil.FieldAttributes)FieldAttributes.Private ||
                rawField.HasConstant || rawField.HasCustomAttributes &&
                    rawField.CustomAttributes.Count != 0 ||
                !(rawField.FieldType is TypeReference rawType) ||
                rawField.FieldType is TypeSpecification ||
                !string.Equals(rawType.FullName, "Expressive.Expression",
                    StringComparison.Ordinal) ||
                !(rawType.Scope is AssemblyNameReference reference) ||
                !IsExactFirstPassReference(reference))
                return false;

            Assembly[] loaded = AppDomain.CurrentDomain.GetAssemblies();
            Assembly selected = null;
            int matchingNames = 0;
            for (int index = 0; index < loaded.Length; index++)
            {
                Assembly candidate = loaded[index];
                if (candidate == null || !string.Equals(LoadedAssemblyNames.SimpleName(candidate),
                        "Assembly-CSharp-firstpass", StringComparison.Ordinal))
                    continue;
                matchingNames++;
                selected = candidate;
            }
            if (matchingNames != 1 || selected == null ||
                !IsExactFirstPassRuntimeIdentity(selected.GetName()))
            {
                AssemblyName candidateIdentity = selected?.GetName();
                error = "Assembly-CSharp-firstpass is missing, ambiguous, or has a different identity " +
                    "(name matches=" + matchingNames + "; identity=" +
                    (candidateIdentity?.FullName ?? "<none>") + "; flags=" +
                    (candidateIdentity == null ? "<none>" : candidateIdentity.Flags.ToString()) + ")";
                return false;
            }

            string path;
            Guid moduleVersionId;
            long length;
            DateTime lastWriteUtc;
            byte[] contentHash;
            string expectedFirstPassSha256;
            long expectedFirstPassLength;
            try
            {
                if (selected.ReflectionOnly) return false;
                moduleVersionId = selected.ManifestModule.ModuleVersionId;
                if (!NativeBootstrapInstalledImageProfiles.TryGetH1Pair(
                        metadataSnapshot.UnityAssembly.ManifestModule.ModuleVersionId,
                        moduleVersionId, out _, out expectedFirstPassSha256,
                        out expectedFirstPassLength))
                {
                    error = "loaded Assembly-CSharp-firstpass MVID is not paired with the reviewed Unity image";
                    return false;
                }
                path = Path.GetFullPath(selected.Location);
                if (!string.Equals(Path.GetFileName(path),
                        "Assembly-CSharp-firstpass.dll", StringComparison.Ordinal) ||
                    !TryReadImageReceipt(path, expectedFirstPassLength,
                        out length, out lastWriteUtc, out contentHash) ||
                    !MatchesSha256(contentHash, expectedFirstPassSha256))
                {
                    error = "Assembly-CSharp-firstpass is not the reviewed installed image";
                    return false;
                }
                if (selected.ManifestModule.ModuleVersionId != moduleVersionId)
                {
                    error = "loaded Assembly-CSharp-firstpass MVID changed during image admission";
                    return false;
                }
            }
            catch (Exception)
            {
                error = "Assembly-CSharp-firstpass image identity could not be inspected safely";
                return false;
            }

            var admitted = new FreshFirstPassImageReceipt(selected, path,
                moduleVersionId, length, lastWriteUtc, contentHash);
            if (!admitted.IsContentCurrent())
            {
                error = "Assembly-CSharp-firstpass changed during firstpass admission";
                return false;
            }
            runtimeAssembly = selected;
            fieldToken = rawField.MetadataToken.ToInt32();
            receipt = admitted;
            error = null;
            return true;
        }

        private static bool IsExactFirstPassReference(AssemblyNameReference reference)
        {
            return reference != null &&
                string.Equals(reference.Name, "Assembly-CSharp-firstpass",
                    StringComparison.Ordinal) &&
                reference.Version == new Version(0, 0, 0, 0) &&
                string.IsNullOrEmpty(reference.Culture) &&
                (reference.PublicKey == null || reference.PublicKey.Length == 0) &&
                (reference.PublicKeyToken == null || reference.PublicKeyToken.Length == 0) &&
                reference.Attributes == (AssemblyAttributes)0;
        }

        private static bool IsExactFirstPassRuntimeIdentity(AssemblyName identity)
        {
            return identity != null &&
                string.Equals(identity.Name, "Assembly-CSharp-firstpass",
                    StringComparison.Ordinal) &&
                identity.Version == new Version(0, 0, 0, 0) &&
                string.IsNullOrEmpty(identity.CultureName) &&
                identity.ContentType == AssemblyContentType.Default &&
                (identity.GetPublicKeyToken() == null ||
                    identity.GetPublicKeyToken().Length == 0) &&
                (identity.GetPublicKey() == null || identity.GetPublicKey().Length == 0) &&
                ((int)identity.Flags == 0 || (int)identity.Flags == 1);
        }

        private static bool TryReadImageReceipt(string path, long expectedLength,
            out long length, out DateTime lastWriteUtc, out byte[] contentHash)
        {
            length = 0;
            lastWriteUtc = default(DateTime);
            contentHash = null;
            try
            {
                var before = new FileInfo(path);
                before.Refresh();
                if (expectedLength <= 0 || !before.Exists ||
                    before.Length != expectedLength) return false;
                DateTime expectedWriteUtc = before.LastWriteTimeUtc;
                if (!TryHashFile(path, expectedLength, out byte[] hash)) return false;
                var after = new FileInfo(path);
                after.Refresh();
                if (!after.Exists || after.Length != expectedLength ||
                    after.LastWriteTimeUtc != expectedWriteUtc) return false;
                length = expectedLength;
                lastWriteUtc = expectedWriteUtc;
                contentHash = hash;
                return true;
            }
            catch (Exception) { return false; }
        }

        private static bool TryHashFile(string path, long expectedLength,
            out byte[] hash)
        {
            hash = null;
            try
            {
                using (var stream = new FileStream(path, FileMode.Open,
                    FileAccess.Read, FileShare.Read))
                {
                    return NativeBootstrapNativeConstructionImageAdmissionReceipt
                        .TryComputeHashOfExactLength(stream, expectedLength, out hash);
                }
            }
            catch (Exception) { return false; }
        }

        private static bool MatchesSha256(byte[] hash, string expectedHex)
        {
            if (hash == null || hash.Length != 32 || expectedHex == null ||
                expectedHex.Length != 64) return false;
            for (int index = 0; index < hash.Length; index++)
            {
                string pair = hash[index].ToString("X2", CultureInfo.InvariantCulture);
                if (expectedHex[index * 2] != pair[0] ||
                    expectedHex[index * 2 + 1] != pair[1]) return false;
            }
            return true;
        }

        private static bool BytesEqual(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != right.Length)
                return false;
            int difference = 0;
            for (int index = 0; index < left.Length; index++)
                difference |= left[index] ^ right[index];
            return difference == 0;
        }

        private static bool TryValidateUnityRuntimeLinks(Assembly unityAssembly,
            out string error)
        {
            error = "reviewed Unity runtime type linkage changed";
            try
            {
                if (unityAssembly == null ||
                    !ReferenceEquals(typeof(UnityEngine.Object).Assembly, unityAssembly) ||
                    !ReferenceEquals(typeof(Vector2).Assembly, unityAssembly) ||
                    !ReferenceEquals(typeof(Mathf).Assembly, unityAssembly))
                    return false;

                Type unityObject = unityAssembly.GetType("UnityEngine.Object", false);
                Type vector2 = unityAssembly.GetType("UnityEngine.Vector2", false);
                Type mathf = unityAssembly.GetType("UnityEngine.Mathf", false);
                if (unityObject == null || vector2 == null || mathf == null ||
                    unityObject.BaseType != typeof(object) ||
                    vector2.BaseType != typeof(ValueType) ||
                    mathf.BaseType != typeof(ValueType) || !vector2.IsValueType ||
                    !mathf.IsValueType)
                    return false;

                Type[] interfaces = vector2.GetInterfaces();
                if (interfaces == null || interfaces.Length != 2)
                    return false;
                bool hasFormattable = false;
                bool hasExactEquatable = false;
                for (int index = 0; index < interfaces.Length; index++)
                {
                    Type candidate = interfaces[index];
                    if (candidate == typeof(IFormattable))
                    {
                        if (hasFormattable) return false;
                        hasFormattable = true;
                        continue;
                    }
                    if (candidate.IsGenericType &&
                        candidate.GetGenericTypeDefinition() == typeof(IEquatable<>) &&
                        candidate.GetGenericArguments().Length == 1 &&
                        candidate.GetGenericArguments()[0] == vector2)
                    {
                        if (hasExactEquatable) return false;
                        hasExactEquatable = true;
                        continue;
                    }
                    return false;
                }
                if (!hasFormattable || !hasExactEquatable)
                    return false;

                error = null;
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool TryResolveTrustedEngineMethods(Assembly unityAssembly,
            NativeBootstrapNativeConstructionMetadataSnapshot metadataSnapshot,
            out MethodBase[] methods, out string error)
        {
            methods = null;
            error = "reviewed Unity leaf methods are unavailable";
            if (unityAssembly == null || metadataSnapshot == null) return false;
            try
            {
                Type vector2 = unityAssembly.GetType("UnityEngine.Vector2", false);
                Type mathf = unityAssembly.GetType("UnityEngine.Mathf", false);
                if (vector2 == null || mathf == null ||
                    !ReferenceEquals(vector2.Assembly, unityAssembly) ||
                    !ReferenceEquals(mathf.Assembly, unityAssembly) ||
                    !ReferenceEquals(vector2.Module, unityAssembly.ManifestModule) ||
                    !ReferenceEquals(mathf.Module, unityAssembly.ManifestModule))
                    return false;
                MethodBase vectorConstructor = vector2.GetConstructor(DeclaredInstance,
                    null, new[] { typeof(float), typeof(float) }, null);
                MethodInfo clamp01 = mathf.GetMethod("Clamp01", DeclaredStatic,
                    null, new[] { typeof(float) }, null);
                if (vectorConstructor == null || clamp01 == null ||
                    vectorConstructor.DeclaringType != vector2 ||
                    vectorConstructor.Attributes != (MethodAttributes.Public |
                        MethodAttributes.HideBySig | MethodAttributes.SpecialName |
                        MethodAttributes.RTSpecialName) ||
                    (vectorConstructor.GetMethodImplementationFlags() != MethodImplAttributes.IL &&
                     vectorConstructor.GetMethodImplementationFlags() !=
                        (MethodImplAttributes.IL | MethodImplAttributes.AggressiveInlining)) ||
                    vectorConstructor.CallingConvention != (CallingConventions.Standard |
                        CallingConventions.HasThis) ||
                    clamp01.DeclaringType != mathf || clamp01.ReturnType != typeof(float) ||
                    clamp01.Attributes != (MethodAttributes.Public | MethodAttributes.Static |
                        MethodAttributes.HideBySig) ||
                    clamp01.GetMethodImplementationFlags() != MethodImplAttributes.IL ||
                    clamp01.CallingConvention != CallingConventions.Standard ||
                    !NativeBootstrapNativeConstructionContracts.TryNormalizeMethodReturnAttributes(
                        vectorConstructor, ParameterAttributes.None, metadataSnapshot, out _) ||
                    !NativeBootstrapNativeConstructionContracts.TryNormalizeMethodReturnAttributes(
                        clamp01, clamp01.ReturnParameter.Attributes, metadataSnapshot, out _) ||
                    clamp01.GetParameters().Length != 1 ||
                    clamp01.GetParameters()[0].ParameterType != typeof(float) ||
                    clamp01.GetParameters()[0].Attributes != ParameterAttributes.None ||
                    !metadataSnapshot.TryProveNoCustomModifiers(vectorConstructor, out _) ||
                    !metadataSnapshot.TryProveNoCustomModifiers(clamp01, out _))
                    return false;

                methods = new MethodBase[] { vectorConstructor, clamp01 };
                error = null;
                return true;
            }
            catch (Exception exception)
            {
                error = "reviewed Unity leaf method linkage could not be inspected safely: " +
                    exception.GetType().FullName;
                return false;
            }
        }

        private static bool ActiveMethodsStillMatch(FreshKernelAdmission admission,
            bool checkBodies, bool checkBackingContent, out string error)
        {
            error = "fresh native active method evidence changed";
            if (admission == null || admission.Snapshot == null ||
                admission.ActiveMethods == null || admission.Pins == null ||
                !admission.Images.IsLoadedIdentitySetCurrent(out error) ||
                admission.FirstPassImage == null ||
                !admission.FirstPassImage.IsIdentityCurrent())
                return false;
            return ActiveMethodsStillMatch(admission.NativeAssembly,
                admission.UnityAssembly, admission.Snapshot, admission.Pins,
                admission.ActiveMethods, admission.FirstPassImage,
                checkBodies, checkBackingContent, out error);
        }

        private static bool ActiveMethodsStillMatch(Assembly nativeAssembly,
            Assembly unityAssembly,
            NativeBootstrapNativeConstructionMetadataSnapshot metadataSnapshot,
            ProfilePin[] pins, MethodBase[] activeMethods,
            FreshFirstPassImageReceipt firstPassImage, bool checkBodies,
            bool checkBackingContent, out string error)
        {
            error = "fresh native active method evidence changed";
            if (nativeAssembly == null || unityAssembly == null || metadataSnapshot == null ||
                pins == null || activeMethods == null || activeMethods.Length != 13 ||
                firstPassImage == null || !firstPassImage.IsIdentityCurrent())
                return false;

            for (int index = 0; index < activeMethods.Length; index++)
            {
                MethodBase method = activeMethods[index];
                if (!HasExactActiveRoot(method, metadataSnapshot) ||
                    !HasPinnedMethod(pins, method, out string expectedHash))
                    return false;
                HarmonyLib.Patches patches = Harmony.GetPatchInfo(method);
                if (patches != null &&
                    ((patches.Prefixes != null && patches.Prefixes.Count != 0) ||
                     (patches.Postfixes != null && patches.Postfixes.Count != 0) ||
                     (patches.Transpilers != null && patches.Transpilers.Count != 0) ||
                     (patches.Finalizers != null && patches.Finalizers.Count != 0)))
                {
                    error = "a patched method is present in the executed fresh kernel closure";
                    return false;
                }
                if (checkBodies)
                {
                    if (!NativeBootstrapNativeConstructionContracts.TryComputeProfileHash(
                            method, nativeAssembly, unityAssembly, metadataSnapshot,
                            out string actualHash, out _) ||
                        !string.Equals(actualHash, expectedHash, StringComparison.Ordinal))
                    {
                        error = "an executed fresh kernel method no longer matches its pinned body";
                        return false;
                    }
                }
            }

            if (checkBackingContent)
            {
                // This call hashes the exact images used to create this retained
                // snapshot. Cheap source-currentness fences only check loaded
                // identities; full content/profile admission is repeated before
                // copying private state to an adapter.
                var receipt = metadataSnapshot.CreateAdmissionReceipt();
                if (!receipt.IsBackingContentCurrent(out error) ||
                    !firstPassImage.IsContentCurrent())
                {
                    if (string.IsNullOrEmpty(error))
                        error = "the admitted Assembly-CSharp-firstpass backing image changed";
                    return false;
                }
            }
            error = null;
            return true;
        }

        private static bool HasExactActiveRoot(MethodBase method,
            NativeBootstrapNativeConstructionMetadataSnapshot metadataSnapshot)
        {
            if (method == null || method.DeclaringType == null || method.IsGenericMethod ||
                method.ContainsGenericParameters ||
                !ReferenceEquals(method.Module, method.Module.Assembly.ManifestModule) ||
                !metadataSnapshot.TryProveNoCustomModifiers(method, out _))
                return false;

            bool isTypeInitializer = method.Name == ".cctor";
            bool isConstructor = method.Name == ".ctor";
            bool isGetter = method.Name == "get_VERSION";
            MethodAttributes expectedAttributes;
            CallingConventions expectedCallingConvention;
            bool expectedStatic;
            if (isTypeInitializer)
            {
                expectedAttributes = MethodAttributes.Private | MethodAttributes.Static |
                    MethodAttributes.HideBySig | MethodAttributes.SpecialName |
                    MethodAttributes.RTSpecialName;
                expectedCallingConvention = CallingConventions.Standard;
                expectedStatic = true;
            }
            else if (isConstructor)
            {
                expectedAttributes = MethodAttributes.Public | MethodAttributes.HideBySig |
                    MethodAttributes.SpecialName | MethodAttributes.RTSpecialName;
                expectedCallingConvention = CallingConventions.Standard |
                    CallingConventions.HasThis;
                expectedStatic = false;
            }
            else if (isGetter)
            {
                expectedAttributes = MethodAttributes.Public | MethodAttributes.Static |
                    MethodAttributes.HideBySig | MethodAttributes.SpecialName;
                expectedCallingConvention = CallingConventions.Standard;
                expectedStatic = true;
            }
            else return false;

            MethodImplAttributes implementation = method.GetMethodImplementationFlags();
            bool vectorConstructor = isConstructor && method.DeclaringType == typeof(Vector2);
            if (implementation != MethodImplAttributes.IL &&
                !(vectorConstructor && implementation == (MethodImplAttributes.IL |
                    MethodImplAttributes.AggressiveInlining)))
                return false;
            if (method.Attributes != expectedAttributes || method.IsStatic != expectedStatic ||
                method.CallingConvention != expectedCallingConvention ||
                method.IsSpecialName != (isTypeInitializer || isConstructor || isGetter) ||
                method.IsConstructor != isConstructor)
                return false;

            Type expectedReturn = isGetter ? typeof(float) : typeof(void);
            if (method is MethodInfo info)
            {
                if (info.ReturnType != expectedReturn ||
                    !NativeBootstrapNativeConstructionContracts.TryNormalizeMethodReturnAttributes(
                        info, info.ReturnParameter.Attributes, metadataSnapshot, out _))
                    return false;
            }
            else if (!(method is ConstructorInfo) || expectedReturn != typeof(void) ||
                !NativeBootstrapNativeConstructionContracts.TryNormalizeMethodReturnAttributes(
                    method, ParameterAttributes.None, metadataSnapshot, out _))
                return false;

            ParameterInfo[] parameters = method.GetParameters();
            int expectedParameterCount = vectorConstructor ? 2 : 0;
            if (parameters.Length != expectedParameterCount) return false;
            for (int index = 0; index < parameters.Length; index++)
                if (parameters[index].Attributes != ParameterAttributes.None ||
                    parameters[index].ParameterType != typeof(float)) return false;
            return true;
        }

        private static bool HasPinnedMethod(ProfilePin[] pins, MethodBase method,
            out string hash)
        {
            hash = null;
            if (pins == null || method == null) return false;
            for (int index = 0; index < pins.Length; index++)
            {
                if (pins[index] == null || !pins[index].Method.Equals(method)) continue;
                hash = pins[index].Hash;
                return !string.IsNullOrEmpty(hash);
            }
            return false;
        }

        internal static bool TryResolveFields(Assembly nativeAssembly,
            Assembly unityAssembly, Assembly firstPassAssembly,
            int parsedExpressionToken, out NativeFields fields, out string error)
        {
            fields = null;
            error = "native fresh personal field surface changed";
            Type item = nativeAssembly.GetType("Item", true);
            Type gameRes = nativeAssembly.GetType("GameRes", true);
            Type balance = nativeAssembly.GetType("GameBalance", true);
            Type balanceBase = nativeAssembly.GetType("GameBalanceBase", true);
            Type baseBalanceObject = nativeAssembly.GetType("BalanceBaseObject", true);
            Type itemDefinition = nativeAssembly.GetType("ItemDefinition", true);
            Type smartExpression = nativeAssembly.GetType("SmartExpression", true);
            Type equipmentType = itemDefinition.GetNestedType("EquipmentType",
                BindingFlags.Public | BindingFlags.NonPublic);
            Type worldZoneDefinition = nativeAssembly.GetType("WorldZoneDefinition", true);
            Type worldGameObject = nativeAssembly.GetType("WorldGameObject", true);
            Type unityObject = unityAssembly.GetType("UnityEngine.Object", true);
            FieldInfo parsedExpression = smartExpression.GetField("_exp",
                BindingFlags.DeclaredOnly | BindingFlags.Public | BindingFlags.NonPublic |
                BindingFlags.Instance);
            var resolved = new NativeFields();
            if (item.BaseType != typeof(object) || gameRes.BaseType != typeof(object) ||
                smartExpression.BaseType != typeof(object) ||
                item.TypeInitializer != null || gameRes.TypeInitializer != null ||
                smartExpression.TypeInitializer == null ||
                !HasExactDeclaredInstanceFields(item, "id", "value", "min_value",
                    "max_value", "linked_id", "self_chance", "common_chance",
                    "chance_group", "is_unique", "multiquality_items", "equipped_as",
                    "drop_zone_id", "worker_unique_id", "_params", "inventory",
                    "secondary_inventory", "_serialize_depth", "_serialized_data",
                    "_cached_drop_zone_id", "_cached_world_zone", "_cached_zone_dur_k",
                    "sub_name", "_definition", "_definition_set", "_definition_set_id") ||
                !HasExactDeclaredInstanceFields(gameRes, "_res_type", "_res_v", "_hp",
                    "_progress", "_money", "_durability") ||
                !HasExactDeclaredInstanceFields(smartExpression, "_expression",
                    "_simplified", "_simpified_float", "_exp", "_wgo", "_character",
                    "_items", "default_value"))
            {
                error = "native Item/GameRes/SmartExpression inherited field layout changed";
                return false;
            }
            if (!TryField(balance, "_instance", balance, true, true,
                    out resolved.BalanceInstance) ||
                !TryField(balanceBase, "_datas", typeof(List<IList>), false, true,
                    out resolved.BalanceDataLists) ||
                !TryField(balanceBase, "_types", typeof(List<Type>), false, true,
                    out resolved.BalanceTypes) ||
                !TryField(balanceBase, "_cache", typeof(List<Dictionary<string, int>>), false, true,
                    out resolved.BalanceCaches) ||
                !TryField(balanceBase, "_cache_created", typeof(bool), false, true,
                    out resolved.BalanceCacheCreated) ||
                !TryField(balance, "items_data", typeof(List<ItemDefinition>), false, false,
                    out resolved.BalanceItems) ||
                !TryField(unityObject, "m_CachedPtr", typeof(IntPtr), false, true,
                    out resolved.UnityCachedPtr) ||
                !TryField(item, "_params", gameRes, false, true,
                    out resolved.ItemParameters) ||
                !TryField(item, "id", typeof(string), false, false,
                    out resolved.ItemId) ||
                !TryField(item, "value", typeof(int), false, false,
                    out resolved.ItemValue) ||
                !TryField(item, "min_value", smartExpression, false, false,
                    out resolved.ItemMinValue) ||
                !TryField(item, "max_value", smartExpression, false, false,
                    out resolved.ItemMaxValue) ||
                !TryField(item, "linked_id", typeof(int), false, false,
                    out resolved.ItemLinkedId) ||
                !TryField(item, "self_chance", smartExpression, false, false,
                    out resolved.ItemSelfChance) ||
                !TryField(item, "common_chance", smartExpression, false, false,
                    out resolved.ItemCommonChance) ||
                !TryField(item, "chance_group", typeof(int), false, false,
                    out resolved.ItemChanceGroup) ||
                !TryField(item, "is_unique", typeof(bool), false, false,
                    out resolved.ItemIsUnique) ||
                !TryField(item, "multiquality_items", typeof(List<string>), false, false,
                    out resolved.ItemMultiqualityItems) ||
                equipmentType == null ||
                !TryField(item, "equipped_as", equipmentType, false, false,
                    out resolved.ItemEquippedAs) ||
                !TryField(item, "drop_zone_id", typeof(string), false, false,
                    out resolved.ItemDropZoneId) ||
                !TryField(item, "worker_unique_id", typeof(long), false, false,
                    out resolved.ItemWorkerUniqueId) ||
                !TryField(item, "_definition", typeof(BalanceBaseObject), false, true,
                    out resolved.ItemDefinitionCache) ||
                !TryField(item, "_definition_set", typeof(bool), false, true,
                    out resolved.ItemDefinitionCacheSet) ||
                !TryField(item, "_definition_set_id", typeof(string), false, true,
                    out resolved.ItemDefinitionCacheId) ||
                !TryField(item, "inventory", typeof(List<Item>), false, false,
                    out resolved.ItemInventory) ||
                !TryField(item, "secondary_inventory", typeof(List<Item>), false, false,
                    out resolved.ItemSecondaryInventory) ||
                !TryField(item, "_serialize_depth", typeof(int), false, true,
                    out resolved.ItemSerializeDepth) ||
                !TryField(item, "_serialized_data", typeof(string), false, true,
                    out resolved.ItemSerializedData) ||
                !TryField(item, "_cached_drop_zone_id", typeof(string), false, true,
                    out resolved.ItemCachedDropZoneId) ||
                !TryField(item, "_cached_world_zone", worldZoneDefinition, false, true,
                    out resolved.ItemCachedWorldZone) ||
                !TryField(item, "_cached_zone_dur_k", typeof(float), false, true,
                    out resolved.ItemCachedZoneDurability) ||
                !TryField(item, "sub_name", typeof(string), false, false,
                    out resolved.ItemSubName) ||
                !TryField(gameRes, "_res_type", typeof(List<string>), false, true,
                    out resolved.ResourceTypes) ||
                !TryField(gameRes, "_res_v", typeof(List<float>), false, true,
                    out resolved.ResourceValues) ||
                !TryField(gameRes, "_hp", typeof(float), false, true,
                    out resolved.ResourceHealth) ||
                !TryField(gameRes, "_progress", typeof(float), false, true,
                    out resolved.ResourceProgress) ||
                !TryField(gameRes, "_money", typeof(float), false, true,
                    out resolved.ResourceMoney) ||
                !TryField(gameRes, "_durability", typeof(float), false, true,
                    out resolved.ResourceDurability) ||
                !TryField(smartExpression, "_expression", typeof(string), false, true,
                    out resolved.SmartExpressionText) ||
                !TryField(smartExpression, "_simplified", typeof(bool), false, true, out _) ||
                !TryField(smartExpression, "_simpified_float", typeof(float), false, true, out _) ||
                !TryField(smartExpression, "_wgo", worldGameObject, false, true, out _) ||
                !TryField(smartExpression, "_character", worldGameObject, false, true, out _) ||
                !TryField(smartExpression, "_items", typeof(List<Item>), false, true, out _) ||
                !TryField(smartExpression, "default_value", typeof(float), false, false, out _) ||
                !TryAdmittedFirstPassField(parsedExpression, smartExpression,
                    nativeAssembly, firstPassAssembly, parsedExpressionToken))
                return false;
            resolved.SmartExpressionParsedExpression = parsedExpression;

            Type gameSave = nativeAssembly.GetType("GameSave", true);
            if (!TryField(gameSave, "unlocked_perks", typeof(List<string>), false, false,
                    out _) ||
                !TryField(gameSave, "equipped_items", typeof(string[]), false, false,
                    out _) ||
                !TryField(gameSave, "buffs", typeof(List<PlayerBuff>), false, false,
                    out _) ||
                !TryField(gameSave, "max_hp", typeof(int), false, false, out _) ||
                !TryField(gameSave, "max_energy", typeof(int), false, false, out _) ||
                !TryField(gameSave, "max_sanity", typeof(int), false, false, out _) ||
                !TryField(gameSave, "game_version", typeof(float), false, false, out _) ||
                itemDefinition.BaseType != baseBalanceObject ||
                !TryField(baseBalanceObject, "id", typeof(string), false, false, out _) ||
                !TryField(itemDefinition, "type", typeof(ItemDefinition.ItemType),
                    false, false, out _) ||
                !TryField(itemDefinition, "bag_size_x", typeof(int), false, false, out _) ||
                !TryField(itemDefinition, "bag_size_y", typeof(int), false, false, out _))
            {
                error = "native personal/default field metadata changed";
                return false;
            }
            if (balance.TypeInitializer == null || balanceBase.TypeInitializer == null ||
                itemDefinition.TypeInitializer == null ||
                unityObject.TypeInitializer == null ||
                nativeAssembly.GetType("Sins", true).TypeInitializer == null ||
                gameSave.TypeInitializer != null ||
                nativeAssembly.GetType("BalanceBaseObject", true).TypeInitializer != null)
            {
                error = "native fresh personal type-initializer surface changed";
                return false;
            }
            fields = resolved;
            error = null;
            return true;
        }

        private static bool TryField(Type declaringType, string name, Type fieldType,
            bool isStatic, bool isPrivate, out FieldInfo field)
        {
            field = declaringType.GetField(name, BindingFlags.DeclaredOnly |
                BindingFlags.Public | BindingFlags.NonPublic |
                (isStatic ? BindingFlags.Static : BindingFlags.Instance));
            return field != null && field.FieldType == fieldType &&
                field.IsStatic == isStatic && field.IsPrivate == isPrivate &&
                !field.IsLiteral && !field.IsInitOnly &&
                field.GetRequiredCustomModifiers().Length == 0 &&
                field.GetOptionalCustomModifiers().Length == 0;
        }

        private static bool TryAdmittedFirstPassField(FieldInfo field,
            Type declaringType, Assembly nativeAssembly, Assembly firstPassAssembly,
            int expectedToken)
        {
            return field != null && declaringType != null &&
                nativeAssembly != null && firstPassAssembly != null &&
                ReferenceEquals(field.DeclaringType, declaringType) &&
                ReferenceEquals(field.Module, nativeAssembly.ManifestModule) &&
                field.MetadataToken == expectedToken &&
                field.FieldType != null &&
                string.Equals(field.FieldType.FullName, "Expressive.Expression",
                    StringComparison.Ordinal) &&
                ReferenceEquals(field.FieldType.Assembly, firstPassAssembly) &&
                field.IsStatic == false && field.IsPrivate &&
                !field.IsLiteral && !field.IsInitOnly &&
                field.GetRequiredCustomModifiers().Length == 0 &&
                field.GetOptionalCustomModifiers().Length == 0;
        }

        private static bool HasExactDeclaredInstanceFields(Type type,
            params string[] expectedNames)
        {
            if (type == null || expectedNames == null) return false;
            var expected = new HashSet<string>(expectedNames, StringComparer.Ordinal);
            if (expected.Count != expectedNames.Length) return false;
            FieldInfo[] fields = type.GetFields(BindingFlags.DeclaredOnly |
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (fields.Length != expected.Count) return false;
            for (int index = 0; index < fields.Length; index++)
                if (!expected.Remove(fields[index].Name)) return false;
            return expected.Count == 0;
        }

        internal static bool TryResolveProfilePins(Assembly nativeAssembly,
            Assembly unityAssembly,
            NativeBootstrapNativeConstructionMetadataSnapshot metadataSnapshot,
            out ProfilePin[] pins, out string error)
        {
            pins = null;
            error = "native fresh personal method surface changed";
            if (metadataSnapshot == null)
            {
                error = "an admitted native construction metadata snapshot is required";
                return false;
            }
            if (!metadataSnapshot.MatchesImageSha256(nativeAssembly,
                    NativeBootstrapInstalledImageProfiles.NativeAssemblyCSharpSha256) ||
                !NativeBootstrapInstalledImageProfiles.MatchesUnityCoreImage(
                    metadataSnapshot, unityAssembly))
            {
                error = "fresh semantic method evidence is not bound to the installed image allowlist";
                return false;
            }
            Type gameSave = nativeAssembly.GetType("GameSave", true);
            Type item = nativeAssembly.GetType("Item", true);
            Type gameRes = nativeAssembly.GetType("GameRes", true);
            Type balance = nativeAssembly.GetType("GameBalance", true);
            Type balanceBase = nativeAssembly.GetType("GameBalanceBase", true);
            Type itemDefinition = nativeAssembly.GetType("ItemDefinition", true);
            Type baseBalanceObject = nativeAssembly.GetType("BalanceBaseObject", true);
            Type smartExpression = nativeAssembly.GetType("SmartExpression", true);
            Type unityObject = unityAssembly.GetType("UnityEngine.Object", true);
            Type vector2 = unityAssembly.GetType("UnityEngine.Vector2", true);
            MethodBase vectorConstructor = vector2.GetConstructor(DeclaredInstance,
                null, new[] { typeof(float), typeof(float) }, null);
            MethodBase clamp01 = unityAssembly.GetType("UnityEngine.Mathf", true).GetMethod(
                "Clamp01", DeclaredStatic, null, new[] { typeof(float) }, null);
            Type sinType = nativeAssembly.GetType("Sins", true);
            Type lazyConsts = nativeAssembly.GetType("LazyConsts", true);

            var resolved = new List<ProfilePin>();
            if (!AddPin(resolved, RequireMethod(gameSave, "InitPlayersInventory", false,
                    typeof(void), Type.EmptyTypes),
                    "00DAA3D56769D606B1EEBD745F0A87C4BEF281B790C8DF92A9353281DBEA04EC",
                    nativeAssembly, unityAssembly, metadataSnapshot) ||
                !AddPin(resolved, gameSave.GetConstructor(DeclaredInstance, null,
                    Type.EmptyTypes, null),
                    "F639ACFEEBC03686FB5FD43387311E85CEB30B9397E5C222F25FB55227515699",
                    nativeAssembly, unityAssembly, metadataSnapshot) ||
                !AddPin(resolved, RequireMethod(item, "SetInventorySize", false,
                    typeof(bool), new[] { typeof(int) }),
                    "5DC1C6BE8EEF8C9E3F418AF637EDA93D54962AD54F4DA7D17F160EB022991529",
                    nativeAssembly, unityAssembly, metadataSnapshot) ||
                !AddPin(resolved, RequireMethod(item, "CheckAndInitBagItem", false,
                    typeof(bool), Type.EmptyTypes),
                    "FBE5927CF18D8624C8BC3E29E722FC051B1FFE1497C4F3E97B1B8EB0AFF3EA12",
                    nativeAssembly, unityAssembly, metadataSnapshot) ||
                !AddPin(resolved, RequirePropertyAccessor(item, "inventory_size", false,
                    typeof(int), true),
                    "266CCCF6B2071CE55802DB371D066C1B5CCA78A0ADDDFE303882A115631CC6DA",
                    nativeAssembly, unityAssembly, metadataSnapshot) ||
                !AddPin(resolved, item.GetConstructor(DeclaredInstance, null,
                    new[] { typeof(string) }, null),
                    "8AD15CFCE78F3B6146C90551117E575B930BD1BA6794BC7C52A474255109884F",
                    nativeAssembly, unityAssembly, metadataSnapshot) ||
                !AddPin(resolved, RequireMethod(item, "SetParam", false,
                    typeof(void), new[] { typeof(string), typeof(float) }),
                    "85E70D429369A9119726517094D3C78CF10CDFB01BAEE1434F36211BAEA85CDE",
                    nativeAssembly, unityAssembly, metadataSnapshot) ||
                !AddPin(resolved, RequirePropertyAccessor(item, "hp", false,
                    typeof(float), true),
                    "244AE380D12248308BECF00EFF91421A0D9C7ED292E826D18CDE7819425DDCF7",
                    nativeAssembly, unityAssembly, metadataSnapshot) ||
                !AddPin(resolved, RequirePropertyAccessor(item, "definition", false,
                    typeof(ItemDefinition), false),
                    "5F66A2DBF22A8D2B9D874A90E5642A45D7073021CAF8FE57A21A44B0AF720A67",
                    nativeAssembly, unityAssembly, metadataSnapshot) ||
                !AddPin(resolved, RequirePropertyAccessor(gameRes, "hp", false,
                    typeof(float), true),
                    "5BB0D87DA2380C33D96F3C2B0AA32DFCAB979FA7DD026F4FBCBC585781BFB1A7",
                    nativeAssembly, unityAssembly, metadataSnapshot) ||
                !AddPin(resolved, RequireMethod(gameRes, "Set", false,
                    typeof(void), new[] { typeof(string), typeof(float) }),
                    "9D6C69DDC79EAFB5010B18A46A7A72825453218ED244471C17B52983AFCD4A05",
                    nativeAssembly, unityAssembly, metadataSnapshot) ||
                !AddPin(resolved, RequirePropertyAccessor(balance, "me", true,
                    balance, false),
                    "DCAE8F8E668871884458D18290C6994176F162A0DAC81FFC610B24F145BBBAEC",
                    nativeAssembly, unityAssembly, metadataSnapshot) ||
                !AddPin(resolved, CloseGenericMethod(balanceBase, "GetDataOrNull", false,
                    new[] { typeof(string) }, typeof(ItemDefinition)),
                    "91492427C45C88DE3E7FF9651AD4172A35274AD3C4DDCD7E4721ACE704EE23C9",
                    nativeAssembly, unityAssembly, metadataSnapshot) ||
                !AddPin(resolved, CloseGenericMethod(balanceBase, "GetElementByID", true,
                    new[] { typeof(List<ItemDefinition>),
                        typeof(Dictionary<string, int>), typeof(string) }, typeof(ItemDefinition)),
                    "B77175D0C6CBF19397518A1003D7D5CEDF4E3FC3F30F98BB78625DB7F256F4A5",
                    nativeAssembly, unityAssembly, metadataSnapshot) ||
                !AddPin(resolved, balanceBase.TypeInitializer,
                    "8886CB1644BD3657503ED21FC51E61F12B96208C0CFF5D240EF772B884A372D7",
                    nativeAssembly, unityAssembly, metadataSnapshot) ||
                !AddPin(resolved, balance.TypeInitializer,
                    "8A26F873506E186610AAEFF5933CDE74F443F589F112E9E5C65D4EBDCC2FF004",
                    nativeAssembly, unityAssembly, metadataSnapshot) ||
                !AddPin(resolved, sinType.TypeInitializer,
                    "8D724BD887C37A614B8AB4D32FB9EF9D74AF7BDDA6910A939071A4712D834A69",
                    nativeAssembly, unityAssembly, metadataSnapshot) ||
                !AddPin(resolved, itemDefinition.TypeInitializer,
                    "D82D8D529F4440709357DAE36C0D3B341AFCD5D1FF4ADC7345464A810CA81D12",
                    nativeAssembly, unityAssembly, metadataSnapshot) ||
                !AddPin(resolved, smartExpression.TypeInitializer,
                    "D357692A0450BBF6DF1FC6139C1DEB293507B5B24ED24601C1199C697B1B29CC",
                    nativeAssembly, unityAssembly, metadataSnapshot) ||
                !AddPin(resolved, itemDefinition.GetConstructor(DeclaredInstance, null,
                    Type.EmptyTypes, null),
                    "C909CAE09EEABD7B9B78B231D65B2C5758F3F4CFEF5BC1BCFC9E7979A03DEB6A",
                    nativeAssembly, unityAssembly, metadataSnapshot) ||
                !AddPin(resolved, baseBalanceObject.GetConstructor(DeclaredInstance, null,
                    Type.EmptyTypes, null),
                    "4C34D6A42EABC11BFD5BC54881B684EBEBA9E4302C3837A8E7102B6202D13239",
                    nativeAssembly, unityAssembly, metadataSnapshot) ||
                !AddPin(resolved, gameRes.GetConstructor(DeclaredInstance, null,
                    Type.EmptyTypes, null),
                    "89F068FC9C92A8C3FEA4FAA1000BF941DBEF81B9A9AC40C83AD0D119C1F26737",
                    nativeAssembly, unityAssembly, metadataSnapshot) ||
                !AddPin(resolved, RequireMethod(unityObject, "op_Implicit", true,
                    typeof(bool), new[] { unityObject }),
                    "927A5892BC6ED327702568BCEBA84445620B151B422C5E5C7ED2CDF4BAF774A0",
                    nativeAssembly, unityAssembly, metadataSnapshot) ||
                !AddPin(resolved, RequireMethod(unityObject, "CompareBaseObjects", true,
                    typeof(bool), new[] { unityObject, unityObject }),
                    "01C15C3DBFAAFEA889071593BB1FFB487B263EB3682E440B3D049A4ACEC223BD",
                    nativeAssembly, unityAssembly, metadataSnapshot) ||
                !AddPin(resolved, RequireMethod(unityObject, "IsNativeObjectAlive", true,
                    typeof(bool), new[] { unityObject }),
                    "9A2A2F85F29363ADBF931D47BD5141B8055F42E2D1974922779A614FAA011D19",
                    nativeAssembly, unityAssembly, metadataSnapshot) ||
                !AddPin(resolved, RequireMethod(unityObject, "GetCachedPtr", false,
                    typeof(IntPtr), Type.EmptyTypes),
                    "6D312C188D93AEC7B8DDB16B0E55F0E306D43022675AE99CEF840D667C5CAD2F",
                    nativeAssembly, unityAssembly, metadataSnapshot) ||
                !AddPin(resolved, unityObject.TypeInitializer,
                    "883180ABDE2B8A6EC8675C2C093F1E287A90909A3D974B14F850E0277B241D36",
                    nativeAssembly, unityAssembly, metadataSnapshot) ||
                !AddPin(resolved, vector2.TypeInitializer,
                    "88F30570498CAA3827AC0C945FDCD32E4EA099D7634AA7EDD988CE74C6461902",
                    nativeAssembly, unityAssembly, metadataSnapshot) ||
                !AddPin(resolved, vectorConstructor,
                    "2A82344D7818B1EAA630A0E060B8740EE0A6C40C961B34A2C5C83A1405D208B7",
                    nativeAssembly, unityAssembly, metadataSnapshot) ||
                !AddPin(resolved, clamp01,
                    "C6AA85623D9AFE6ACDD7FC963C46FF08FF86FB143D112ECA37E88967D8ADDF29",
                    nativeAssembly, unityAssembly, metadataSnapshot))
                return false;

            MethodInfo lazyVersion = RequirePropertyAccessor(lazyConsts, "VERSION",
                true, typeof(float), false) as MethodInfo;
            string lazyVersionHash = lazyVersion == null ? null : NativeProfileHash(
                lazyVersion, nativeAssembly, unityAssembly, metadataSnapshot);
            string lazyCctorHash = lazyConsts.TypeInitializer == null ? null : NativeProfileHash(
                lazyConsts.TypeInitializer, nativeAssembly, unityAssembly, metadataSnapshot);
            if (lazyVersion == null || !string.Equals(
                    lazyVersionHash,
                    "208AC9ACE0E921E0EAD773A542B87E18005D8816C7013209A29616DA2810B7D4",
                    StringComparison.Ordinal) ||
                lazyConsts.TypeInitializer == null || !string.Equals(
                    lazyCctorHash,
                    "F57FD8F54AFD96C24005BA2080D76D9F5893D9A769C17261AC715A1D40B53F73",
                    StringComparison.Ordinal))
                return false;
            resolved.Add(new ProfilePin(lazyVersion,
                "208AC9ACE0E921E0EAD773A542B87E18005D8816C7013209A29616DA2810B7D4"));
            resolved.Add(new ProfilePin(lazyConsts.TypeInitializer,
                "F57FD8F54AFD96C24005BA2080D76D9F5893D9A769C17261AC715A1D40B53F73"));

            pins = resolved.ToArray();
            error = null;
            return true;
        }

        private static readonly BindingFlags DeclaredInstance = BindingFlags.Instance |
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        private static readonly BindingFlags DeclaredStatic = BindingFlags.Static |
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

        private static MethodBase RequireMethod(Type type, string name, bool isStatic,
            Type returnType, Type[] parameters)
        {
            MethodInfo method = type.GetMethod(name,
                (isStatic ? DeclaredStatic : DeclaredInstance), null, parameters, null);
            return method != null && method.ReturnType == returnType ? method : null;
        }

        private static MethodBase RequirePropertyAccessor(Type type, string name,
            bool isStatic, Type propertyType, bool setter)
        {
            PropertyInfo property = type.GetProperty(name,
                isStatic ? DeclaredStatic : DeclaredInstance);
            if (property == null || property.PropertyType != propertyType ||
                property.GetIndexParameters().Length != 0) return null;
            MethodInfo method = setter ? property.GetSetMethod(true) : property.GetGetMethod(true);
            return method != null && method.IsStatic == isStatic ? method : null;
        }

        private static MethodBase CloseGenericMethod(Type type, string name,
            bool isStatic, Type[] parameters, Type argument)
        {
            MethodInfo[] methods = type.GetMethods(isStatic ? DeclaredStatic : DeclaredInstance);
            MethodInfo matched = null;
            for (int index = 0; index < methods.Length; index++)
            {
                MethodInfo candidate = methods[index];
                if (candidate.Name != name || !candidate.IsGenericMethodDefinition ||
                    candidate.GetGenericArguments().Length != 1) continue;
                ParameterInfo[] candidateParameters = candidate.GetParameters();
                if (candidateParameters.Length != parameters.Length) continue;
                bool matches = true;
                for (int parameterIndex = 0; parameterIndex < parameters.Length; parameterIndex++)
                {
                    Type expected = parameters[parameterIndex];
                    Type actual = candidateParameters[parameterIndex].ParameterType;
                    if (!MatchesClosedGenericParameter(actual, expected, candidate,
                            argument))
                    { matches = false; break; }
                }
                if (!matches) continue;
                if (matched != null) return null;
                matched = candidate;
            }
            if (matched == null) return null;
            try
            {
                MethodInfo closed = matched.MakeGenericMethod(argument);
                return closed.ReturnType == argument ? closed : null;
            }
            catch (Exception) { return null; }
        }

        private static bool MatchesClosedGenericParameter(Type formal, Type expected,
            MethodInfo genericMethod, Type argument)
        {
            if (formal == null || expected == null) return false;
            if (formal.IsGenericParameter)
                return formal.DeclaringMethod != null &&
                    formal.DeclaringMethod.Equals(genericMethod) &&
                    formal.GenericParameterPosition == 0 && expected == argument;
            if (formal.IsArray)
                return expected.IsArray && formal.GetArrayRank() == expected.GetArrayRank() &&
                    MatchesClosedGenericParameter(formal.GetElementType(),
                        expected.GetElementType(), genericMethod, argument);
            if (formal.IsByRef || formal.IsPointer)
                return expected.IsByRef == formal.IsByRef &&
                    expected.IsPointer == formal.IsPointer &&
                    MatchesClosedGenericParameter(formal.GetElementType(),
                        expected.GetElementType(), genericMethod, argument);
            if (formal.IsGenericType && formal.ContainsGenericParameters)
            {
                if (!expected.IsGenericType ||
                    formal.GetGenericTypeDefinition() != expected.GetGenericTypeDefinition())
                    return false;
                Type[] formalArguments = formal.GetGenericArguments();
                Type[] expectedArguments = expected.GetGenericArguments();
                if (formalArguments.Length != expectedArguments.Length) return false;
                for (int index = 0; index < formalArguments.Length; index++)
                    if (!MatchesClosedGenericParameter(formalArguments[index],
                            expectedArguments[index], genericMethod, argument)) return false;
                return true;
            }
            return formal == expected;
        }

        private static bool AddPin(List<ProfilePin> pins, MethodBase method,
            string expectedHash, Assembly nativeAssembly, Assembly unityAssembly,
            NativeBootstrapNativeConstructionMetadataSnapshot metadataSnapshot)
        {
            if (method == null) return false;
            if (!IsExecutedFreshKernelMethod(method))
            {
                // These methods model the installed fresh initializer's final
                // values but are deliberately never executed by this producer.
                // Their exact body evidence is the fixed SHA-256 allowlist of
                // the same retained passive native/Unity image snapshot above;
                // runtime IL/profile reflection here would reject ordinary
                // Harmony NoInlining mutations despite no call being made.
                if (!HasExactImageBoundSignature(method, metadataSnapshot))
                    return false;
                pins.Add(new ProfilePin(method, null));
                return true;
            }
            string actualHash = null;
            string profileError = null;
            if (!NativeBootstrapNativeConstructionContracts.TryComputeProfileHash(
                    method, nativeAssembly, unityAssembly, metadataSnapshot,
                    out actualHash, out profileError) ||
                !string.Equals(actualHash, expectedHash, StringComparison.Ordinal))
            {
                return false;
            }
            pins.Add(new ProfilePin(method, expectedHash));
            return true;
        }

        private static bool IsExecutedFreshKernelMethod(MethodBase method)
        {
            if (method == null) return false;
            Type declaring = method.DeclaringType;
            string name = method.Name;
            if (name == ".cctor")
                return declaring == typeof(GameBalanceBase) ||
                    declaring == typeof(GameBalance) || declaring == typeof(Sins) ||
                    declaring == typeof(LazyConsts) ||
                    declaring == typeof(ItemDefinition) ||
                    declaring == typeof(SmartExpression) ||
                    declaring == typeof(UnityEngine.Object) ||
                    declaring == typeof(Vector2);
            if (declaring == typeof(LazyConsts) && name == "get_VERSION") return true;
            if (declaring == typeof(Vector2) && name == ".ctor") return true;
            if (declaring == typeof(ItemDefinition) && name == ".ctor") return true;
            if (declaring == typeof(BalanceBaseObject) && name == ".ctor") return true;
            return declaring == typeof(GameRes) && name == ".ctor";
        }

        private static bool HasExactImageBoundSignature(MethodBase method,
            NativeBootstrapNativeConstructionMetadataSnapshot metadataSnapshot)
        {
            if (method == null || method.DeclaringType == null || metadataSnapshot == null ||
                !ReferenceEquals(method.Module, method.Module.Assembly.ManifestModule) ||
                !metadataSnapshot.TryProveNoCustomModifiers(method, out _))
                return false;
            if (method is MethodInfo info)
            {
                if (!NativeBootstrapNativeConstructionContracts.TryNormalizeMethodReturnAttributes(
                        info, info.ReturnParameter.Attributes, metadataSnapshot, out _))
                    return false;
            }
            else if (!(method is ConstructorInfo) ||
                !NativeBootstrapNativeConstructionContracts.TryNormalizeMethodReturnAttributes(
                    method, ParameterAttributes.None, metadataSnapshot, out _))
                return false;
            ParameterInfo[] parameters = method.GetParameters();
            for (int index = 0; index < parameters.Length; index++)
                if (parameters[index].Attributes != ParameterAttributes.None) return false;
            return true;
        }

        private static string NativeProfileHash(MethodBase method,
            Assembly nativeAssembly, Assembly unityAssembly,
            NativeBootstrapNativeConstructionMetadataSnapshot metadataSnapshot)
        {
            return NativeBootstrapNativeConstructionContracts.TryComputeProfileHash(
                method, nativeAssembly, unityAssembly, metadataSnapshot,
                out string hash, out _) ? hash : null;
        }

        private static MethodBase[] PinMethods(ProfilePin[] pins)
        {
            var methods = new MethodBase[pins.Length];
            for (int index = 0; index < pins.Length; index++)
                methods[index] = pins[index].Method;
            return methods;
        }

        private static void AddUniqueMethod(MethodBase[] methods, ref int count,
            MethodBase method)
        {
            if (method == null) return;
            for (int index = 0; index < count; index++)
                if (methods[index].Equals(method)) return;
            methods[count++] = method;
        }

        internal static bool ProfilesAndPatchesStillMatch(MethodBase[] methods,
            Assembly nativeAssembly, Assembly unityAssembly)
        {
            if (methods == null) return false;
            for (int index = 0; index < methods.Length; index++)
            {
                MethodBase method = methods[index];
                if (method == null) return false;
                HarmonyLib.Patches patches = Harmony.GetPatchInfo(method);
                if (patches != null &&
                    ((patches.Prefixes != null && patches.Prefixes.Count != 0) ||
                     (patches.Postfixes != null && patches.Postfixes.Count != 0) ||
                     (patches.Transpilers != null && patches.Transpilers.Count != 0) ||
                     (patches.Finalizers != null && patches.Finalizers.Count != 0)))
                    return false;

                // Construction graph methods have their separate original
                // golden table. Additional closure members are checked against
                // fixed pins before this method list is admitted.
                if (!ReferenceEquals(method.Module.Assembly, nativeAssembly) &&
                    !ReferenceEquals(method.Module.Assembly, unityAssembly))
                    return false;
            }
            return true;
        }

        private static bool TryReadNonzeroCachedPtr(GameBalance balance,
            FieldInfo cachedPtrField, out IntPtr pointer)
        {
            pointer = IntPtr.Zero;
            try
            {
                pointer = (IntPtr)cachedPtrField.GetValue(balance);
                return pointer != IntPtr.Zero;
            }
            catch (Exception) { return false; }
        }

        internal static bool TryCaptureCatalog(GameBalance balance, IntPtr cachedPtr,
            NativeFields fields, out CatalogSnapshot snapshot, out string error)
        {
            snapshot = null;
            error = "active inventory catalog is missing, uncached, or contradictory";
            try
            {
                if (ReferenceEquals(balance, null) || balance.GetType() != typeof(GameBalance) ||
                    !ReferenceEquals(fields.BalanceInstance.GetValue(null), balance) ||
                    cachedPtr == IntPtr.Zero ||
                    !(fields.BalanceDataLists.GetValue(balance) is List<IList> dataLists) ||
                    !(fields.BalanceTypes.GetValue(balance) is List<Type> types) ||
                    !(fields.BalanceCaches.GetValue(balance) is
                        List<Dictionary<string, int>> caches) ||
                    !(fields.BalanceItems.GetValue(balance) is List<ItemDefinition> items) ||
                    !(bool)fields.BalanceCacheCreated.GetValue(balance) ||
                    dataLists.GetType() != typeof(List<IList>) ||
                    types.GetType() != typeof(List<Type>) ||
                    caches.GetType() != typeof(List<Dictionary<string, int>>) ||
                    items.GetType() != typeof(List<ItemDefinition>) ||
                    dataLists.Count == 0 || dataLists.Count > MaximumBalanceBuckets ||
                    dataLists.Count != types.Count || dataLists.Count != caches.Count ||
                    items.Count == 0 || items.Count > MaximumCatalogEntries)
                    return false;

                var dataRoots = new IList[dataLists.Count];
                var typeValues = new Type[types.Count];
                var cacheRoots = new Dictionary<string, int>[caches.Count];
                var cacheComparers = new IEqualityComparer<string>[caches.Count];
                var dataContents = new object[dataLists.Count][];
                var cacheContents = new KeyValuePair<string, int>[caches.Count][];
                int totalEntries = 0;
                int itemIndex = -1;
                for (int index = 0; index < dataLists.Count; index++)
                {
                    IList data = dataLists[index];
                    Type elementType = types[index];
                    Dictionary<string, int> cache = caches[index];
                    if (data == null || elementType == null || cache == null ||
                        data.GetType().IsGenericType == false ||
                        data.GetType().GetGenericTypeDefinition() != typeof(List<>) ||
                        data.GetType().GetGenericArguments().Length != 1 ||
                        data.GetType().GetGenericArguments()[0] != elementType ||
                        cache.GetType() != typeof(Dictionary<string, int>) ||
                        !ReferenceEquals(cache.Comparer, EqualityComparer<string>.Default) ||
                        data.Count != cache.Count ||
                        totalEntries > MaximumCatalogEntries - data.Count)
                        return false;
                    totalEntries += data.Count;
                    dataRoots[index] = data;
                    typeValues[index] = elementType;
                    cacheRoots[index] = cache;
                    cacheComparers[index] = cache.Comparer;
                    var entries = new object[data.Count];
                    for (int entryIndex = 0; entryIndex < data.Count; entryIndex++)
                        entries[entryIndex] = data[entryIndex];
                    dataContents[index] = entries;

                    var cacheEntriesForType = new KeyValuePair<string, int>[cache.Count];
                    var indexes = new bool[data.Count];
                    int cachePosition = 0;
                    foreach (KeyValuePair<string, int> entry in cache)
                    {
                        if (string.IsNullOrEmpty(entry.Key) || entry.Value < 0 ||
                            entry.Value >= data.Count || indexes[entry.Value])
                            return false;
                        indexes[entry.Value] = true;
                        cacheEntriesForType[cachePosition++] = entry;
                    }
                    if (cachePosition != data.Count || !SameSetIndexes(indexes))
                        return false;
                    cacheContents[index] = cacheEntriesForType;

                    if (elementType == typeof(ItemDefinition))
                    {
                        if (itemIndex != -1 || !ReferenceEquals(data, items))
                            return false;
                        itemIndex = index;
                    }
                }
                if (itemIndex < 0 || itemIndex >= caches.Count ||
                    !ReferenceEquals(dataLists[itemIndex], items))
                    return false;
                int itemDefinitionTypeCount = 0;
                for (int index = 0; index < types.Count; index++)
                    if (types[index] == typeof(ItemDefinition)) itemDefinitionTypeCount++;
                if (itemDefinitionTypeCount != 1) return false;

                var itemDefinitions = new ItemDefinition[items.Count];
                var itemIds = new string[items.Count];
                var itemTypes = new int[items.Count];
                var bagX = new int[items.Count];
                var bagY = new int[items.Count];
                var seenIds = new HashSet<string>(StringComparer.Ordinal);
                int inventoryIndex = -1;
                for (int index = 0; index < items.Count; index++)
                {
                    ItemDefinition definition = items[index];
                    if (ReferenceEquals(definition, null) ||
                        definition.GetType() != typeof(ItemDefinition) ||
                        string.IsNullOrEmpty(definition.id) || !seenIds.Add(definition.id))
                        return false;
                    itemDefinitions[index] = definition;
                    itemIds[index] = definition.id;
                    if (!Enum.IsDefined(typeof(ItemDefinition.ItemType), definition.type))
                        return false;
                    itemTypes[index] = (int)definition.type;
                    bagX[index] = definition.bag_size_x;
                    bagY[index] = definition.bag_size_y;
                    if (bagX[index] < 0 || bagY[index] < 0) return false;
                    if (string.Equals(definition.id, "inventory", StringComparison.Ordinal))
                    {
                        if (inventoryIndex != -1) return false;
                        inventoryIndex = index;
                    }
                }

                Dictionary<string, int> itemCache = caches[itemIndex];
                var cacheEntries = new KeyValuePair<string, int>[itemCache.Count];
                var seenCacheIndexes = new bool[items.Count];
                int cacheEntryIndex = 0;
                int cachedInventoryIndex = -1;
                foreach (KeyValuePair<string, int> entry in itemCache)
                {
                    if (string.IsNullOrEmpty(entry.Key) || entry.Value < 0 ||
                        entry.Value >= items.Count || seenCacheIndexes[entry.Value] ||
                        !string.Equals(items[entry.Value].id, entry.Key,
                            StringComparison.Ordinal))
                        return false;
                    seenCacheIndexes[entry.Value] = true;
                    cacheEntries[cacheEntryIndex++] = entry;
                    if (string.Equals(entry.Key, "inventory", StringComparison.Ordinal))
                        cachedInventoryIndex = entry.Value;
                }
                if (cacheEntryIndex != items.Count ||
                    !SameSetIndexes(seenCacheIndexes) ||
                    (inventoryIndex < 0 && cachedInventoryIndex >= 0) ||
                    (inventoryIndex >= 0 && cachedInventoryIndex != inventoryIndex))
                    return false;

                ItemDefinition inventory = inventoryIndex < 0 ? null :
                    itemDefinitions[inventoryIndex];
                bool hasInventoryDefinition = !ReferenceEquals(inventory, null);
                int inventoryType = hasInventoryDefinition ? itemTypes[inventoryIndex] : 0;
                int inventoryBagX = hasInventoryDefinition ? bagX[inventoryIndex] : 0;
                int inventoryBagY = hasInventoryDefinition ? bagY[inventoryIndex] : 0;
                if (hasInventoryDefinition &&
                    inventory.type == ItemDefinition.ItemType.Bag &&
                    (inventoryBagX <= 0 || inventoryBagY <= 0 ||
                     (long)inventoryBagX * inventoryBagY > 4096L))
                    return false;
                if (!ReferenceEquals(fields.BalanceInstance.GetValue(null), balance) ||
                    !TryReadNonzeroCachedPtr(balance, fields.UnityCachedPtr,
                        out IntPtr currentPointer) || currentPointer != cachedPtr)
                    return false;

                snapshot = new CatalogSnapshot(balance, dataLists, types, caches,
                    items, dataRoots, typeValues, cacheRoots, dataContents,
                    cacheComparers, cacheContents,
                    itemDefinitions, itemIds, itemTypes, bagX, bagY, cacheEntries,
                    itemIndex, inventory, inventoryType, inventoryBagX,
                    inventoryBagY, cachedPtr);
                error = null;
                return true;
            }
            catch (Exception) { return false; }
        }

        private static bool SameSetIndexes(bool[] values)
        {
            for (int index = 0; index < values.Length; index++)
                if (!values[index]) return false;
            return true;
        }

        internal static bool CatalogStillMatches(CatalogSnapshot admitted,
            NativeFields fields)
        {
            try
            {
                if (admitted == null || fields == null)
                    return false;
                if (!ReferenceEquals(fields.BalanceInstance.GetValue(null), admitted.Balance) ||
                    !TryReadNonzeroCachedPtr(admitted.Balance, fields.UnityCachedPtr,
                        out IntPtr ptr) || ptr != admitted.BalanceCachedPtr ||
                    !TryCaptureCatalog(admitted.Balance, ptr, fields,
                        out CatalogSnapshot current, out _))
                    return false;
                return SameCatalog(admitted, current);
            }
            catch (Exception) { return false; }
        }

        private static bool SameCatalog(CatalogSnapshot left, CatalogSnapshot right)
        {
            if (left == null || right == null ||
                !ReferenceEquals(left.Balance, right.Balance) ||
                left.BalanceCachedPtr != right.BalanceCachedPtr ||
                !ReferenceEquals(left.DataLists, right.DataLists) ||
                !ReferenceEquals(left.Types, right.Types) ||
                !ReferenceEquals(left.Caches, right.Caches) ||
                !ReferenceEquals(left.Items, right.Items) ||
                left.ItemTypeIndex != right.ItemTypeIndex ||
                !ReferenceEquals(left.InventoryDefinition, right.InventoryDefinition) ||
                left.InventoryType != right.InventoryType ||
                left.InventoryBagSizeX != right.InventoryBagSizeX ||
                left.InventoryBagSizeY != right.InventoryBagSizeY ||
                !SameRefs(left.DataListRoots, right.DataListRoots) ||
                !SameRefs(left.DataTypes, right.DataTypes) ||
                !SameRefs(left.CacheRoots, right.CacheRoots) ||
                !SameRefs(left.CacheComparers, right.CacheComparers) ||
                left.DataContents.Length != right.DataContents.Length ||
                left.CacheContents.Length != right.CacheContents.Length ||
                left.ItemIds.Length != right.ItemIds.Length ||
                !SameRefs(left.ItemDefinitions, right.ItemDefinitions) ||
                !SameStrings(left.ItemIds, right.ItemIds) ||
                !SameInts(left.ItemTypeValues, right.ItemTypeValues) ||
                !SameInts(left.BagSizeX, right.BagSizeX) ||
                !SameInts(left.BagSizeY, right.BagSizeY) ||
                !SameCacheEntries(left.ItemCacheEntries, right.ItemCacheEntries))
                return false;
            for (int index = 0; index < left.DataContents.Length; index++)
                if (!SameRefs(left.DataContents[index], right.DataContents[index]))
                    return false;
            for (int index = 0; index < left.CacheContents.Length; index++)
                if (!SameCacheEntries(left.CacheContents[index], right.CacheContents[index]))
                    return false;
            return true;
        }

        private static bool SameRefs(Array left, Array right)
        {
            if (left == null || right == null || left.Length != right.Length) return false;
            for (int index = 0; index < left.Length; index++)
                if (!ReferenceEquals(left.GetValue(index), right.GetValue(index))) return false;
            return true;
        }

        private static bool SameStrings(string[] left, string[] right)
        {
            if (left == null || right == null || left.Length != right.Length) return false;
            for (int index = 0; index < left.Length; index++)
                if (!string.Equals(left[index], right[index], StringComparison.Ordinal))
                    return false;
            return true;
        }

        private static bool SameInts(int[] left, int[] right)
        {
            if (left == null || right == null || left.Length != right.Length) return false;
            for (int index = 0; index < left.Length; index++)
                if (left[index] != right[index]) return false;
            return true;
        }

        private static bool SameCacheEntries(KeyValuePair<string, int>[] left,
            KeyValuePair<string, int>[] right)
        {
            if (left == null || right == null || left.Length != right.Length) return false;
            var map = new Dictionary<string, int>(StringComparer.Ordinal);
            for (int index = 0; index < left.Length; index++)
            {
                if (map.ContainsKey(left[index].Key)) return false;
                map.Add(left[index].Key, left[index].Value);
            }
            for (int index = 0; index < right.Length; index++)
                if (!map.TryGetValue(right[index].Key, out int value) || value != right[index].Value)
                    return false;
            return true;
        }

        private static bool TryReadSinNames(out string[] names)
        {
            names = null;
            string[] actual = Sins.SIN_NAMES;
            string[] expected = { "_greed", "_sloth", "_wrath", "_envy",
                "_glut", "_lust", "_pride" };
            if (!SameStrings(actual, expected)) return false;
            names = (string[])actual.Clone();
            return true;
        }

        internal static bool SinNamesMatch(string[] expected)
        {
            try { return SameStrings(Sins.SIN_NAMES, expected); }
            catch (Exception) { return false; }
        }

        private static bool TryReadGameVersion(out float version)
        {
            try
            {
                version = LazyConsts.VERSION;
                return FloatBits(version) == FloatBits(1.407f);
            }
            catch (Exception) { version = 0f; return false; }
        }

        internal static int FloatBits(float value)
        {
            return BitConverter.ToInt32(BitConverter.GetBytes(value), 0);
        }

        internal static GameRes ReadItemParameters(Item item)
        {
            FieldInfo field = typeof(Item).GetField("_params", DeclaredInstance);
            return field?.GetValue(item) as GameRes;
        }

        private static bool MatchesOwnedRecordCore(Item item, GameRes parameters,
            CatalogSnapshot catalog, List<string> keys, List<float> values,
            string[] sinNames, NativeFields fields)
        {
            List<string> candidateKeys = fields?.ResourceTypes?.GetValue(parameters)
                as List<string>;
            List<float> candidateValues = fields?.ResourceValues?.GetValue(parameters)
                as List<float>;
            if (item == null || parameters == null || catalog == null ||
                keys == null || values == null || sinNames == null || fields == null ||
                item.GetType() != typeof(Item) || parameters.GetType() != typeof(GameRes) ||
                !string.Equals(item.id, "inventory", StringComparison.Ordinal) ||
                item.value != 1 || item.is_unique || item.linked_id != -1 ||
                item.chance_group != -1 || item.worker_unique_id != -1L ||
                item.multiquality_items == null || item.multiquality_items.Count != 0 ||
                item.drop_zone_id != string.Empty || item.sub_name != string.Empty ||
                item.equipped_as != (ItemDefinition.EquipmentType)0 ||
                item.inventory == null || item.inventory.GetType() != typeof(List<Item>) ||
                item.inventory.Count != 0 || item.secondary_inventory == null ||
                ReferenceEquals(item.inventory, item.secondary_inventory) ||
                item.secondary_inventory.GetType() != typeof(List<Item>) ||
                item.secondary_inventory.Count != 0 ||
                item.min_value != null || item.max_value != null ||
                !SmartExpressionMatches(item.self_chance,
                    fields.SmartExpressionParsedExpression) ||
                !SmartExpressionMatches(item.common_chance,
                    fields.SmartExpressionParsedExpression) ||
                ReferenceEquals(item.self_chance, item.common_chance) ||
                !ReferenceEquals(ReadItemParameters(item), parameters) ||
                keys.GetType() != typeof(List<string>) ||
                values.GetType() != typeof(List<float>) || keys.Count != 9 ||
                values.Count != keys.Count || candidateKeys == null ||
                candidateValues == null ||
                candidateKeys.GetType() != typeof(List<string>) ||
                candidateValues.GetType() != typeof(List<float>) ||
                candidateKeys.Count != keys.Count ||
                candidateValues.Count != values.Count ||
                !string.Equals(keys[0], "inventory_size", StringComparison.Ordinal) ||
                !string.Equals(keys[1], "sanity", StringComparison.Ordinal) ||
                !string.Equals(keys[2], "energy", StringComparison.Ordinal))
                return false;

            for (int index = 0; index < keys.Count; index++)
                if (!string.Equals(candidateKeys[index], keys[index],
                        StringComparison.Ordinal) ||
                    !SameFloat(candidateValues[index], values[index]))
                    return false;

            for (int index = 1; index < 7; index++)
                if (!string.Equals(candidateKeys[index + 2], sinNames[index],
                        StringComparison.Ordinal)) return false;
            if (!SameFloat(candidateValues[0], 20f) ||
                !SameFloat(candidateValues[1], 100f) ||
                !SameFloat(candidateValues[2], 100f)) return false;
            for (int index = 3; index < candidateValues.Count; index++)
                if (!SameFloat(candidateValues[index], 250f)) return false;

            FieldInfo serializeDepth = typeof(Item).GetField("_serialize_depth", DeclaredInstance);
            FieldInfo serializedData = typeof(Item).GetField("_serialized_data", DeclaredInstance);
            FieldInfo cachedDropZoneId = typeof(Item).GetField("_cached_drop_zone_id", DeclaredInstance);
            FieldInfo cachedWorldZone = typeof(Item).GetField("_cached_world_zone", DeclaredInstance);
            FieldInfo cachedZoneDurability = typeof(Item).GetField("_cached_zone_dur_k", DeclaredInstance);
            if (serializeDepth == null || serializedData == null || cachedDropZoneId == null ||
                cachedWorldZone == null || cachedZoneDurability == null ||
                (int)serializeDepth.GetValue(item) != 0 ||
                !string.Equals((string)serializedData.GetValue(item), string.Empty,
                    StringComparison.Ordinal) ||
                !string.Equals((string)cachedDropZoneId.GetValue(item), string.Empty,
                    StringComparison.Ordinal) ||
                !ReferenceEquals(cachedWorldZone.GetValue(item), null) ||
                !SameFloat((float)cachedZoneDurability.GetValue(item), 1f))
                return false;

            FieldInfo resourceHealth = typeof(GameRes).GetField("_hp", DeclaredInstance);
            FieldInfo resourceProgress = typeof(GameRes).GetField("_progress", DeclaredInstance);
            FieldInfo resourceMoney = typeof(GameRes).GetField("_money", DeclaredInstance);
            FieldInfo resourceDurability = typeof(GameRes).GetField("_durability", DeclaredInstance);
            FieldInfo definitionCache = typeof(Item).GetField("_definition", DeclaredInstance);
            FieldInfo definitionCacheSet = typeof(Item).GetField("_definition_set", DeclaredInstance);
            FieldInfo definitionCacheId = typeof(Item).GetField("_definition_set_id", DeclaredInstance);
            if (resourceHealth == null || resourceProgress == null || resourceMoney == null ||
                resourceDurability == null || definitionCache == null ||
                definitionCacheSet == null || definitionCacheId == null ||
                !SameFloat((float)resourceHealth.GetValue(parameters), 100f) ||
                !SameFloat((float)resourceProgress.GetValue(parameters), 0f) ||
                !SameFloat((float)resourceMoney.GetValue(parameters), 0f) ||
                !SameFloat((float)resourceDurability.GetValue(parameters), 1f) ||
                !(bool)definitionCacheSet.GetValue(item) ||
                !string.Equals((string)definitionCacheId.GetValue(item), "inventory",
                    StringComparison.Ordinal) ||
                !ReferenceEquals(definitionCache.GetValue(item), catalog.InventoryDefinition))
                return false;

            FieldInfo resourceTypes = typeof(GameRes).GetField("_res_type", DeclaredInstance);
            FieldInfo resourceValues = typeof(GameRes).GetField("_res_v", DeclaredInstance);
            if (resourceTypes == null || resourceValues == null ||
                !ReferenceEquals(resourceTypes.GetValue(parameters), candidateKeys) ||
                !ReferenceEquals(resourceValues.GetValue(parameters), candidateValues))
                return false;

            for (int index = 0; index < catalog.ItemDefinitions.Length; index++)
                if (ReferenceEquals(catalog.ItemDefinitions[index].parameters, parameters))
                    return false;

            return true;
        }

        private static bool SmartExpressionMatches(SmartExpression expression,
            FieldInfo parsedExpression)
        {
            if (ReferenceEquals(expression, null) || parsedExpression == null ||
                expression.GetType() != typeof(SmartExpression)) return false;
            FieldInfo text = typeof(SmartExpression).GetField("_expression", DeclaredInstance);
            FieldInfo simplified = typeof(SmartExpression).GetField("_simplified", DeclaredInstance);
            FieldInfo simplifiedFloat = typeof(SmartExpression).GetField(
                "_simpified_float", DeclaredInstance);
            FieldInfo wgo = typeof(SmartExpression).GetField("_wgo", DeclaredInstance);
            FieldInfo character = typeof(SmartExpression).GetField("_character", DeclaredInstance);
            FieldInfo items = typeof(SmartExpression).GetField("_items", DeclaredInstance);
            FieldInfo defaultValue = typeof(SmartExpression).GetField(
                "default_value", DeclaredInstance);
            return text != null && simplified != null && simplifiedFloat != null &&
                parsedExpression != null && wgo != null && character != null &&
                items != null && defaultValue != null &&
                string.Equals((string)text.GetValue(expression), string.Empty,
                    StringComparison.Ordinal) &&
                !(bool)simplified.GetValue(expression) &&
                SameFloat((float)simplifiedFloat.GetValue(expression), 0f) &&
                ReferenceEquals(parsedExpression.GetValue(expression), null) &&
                ReferenceEquals(wgo.GetValue(expression), null) &&
                ReferenceEquals(character.GetValue(expression), null) &&
                ReferenceEquals(items.GetValue(expression), null) &&
                SameFloat((float)defaultValue.GetValue(expression), 0f);
        }

        private static bool SameFloat(float left, float right)
        {
            return FloatBits(left) == FloatBits(right);
        }

        internal static bool MatchesOwnedRecord(Item item, GameRes parameters,
            CatalogSnapshot catalog, List<string> keys, List<float> values,
            string[] sinNames, NativeFields fields)
        {
            try { return MatchesOwnedRecordCore(item, parameters, catalog, keys,
                values, sinNames, fields); }
            catch (Exception) { return false; }
        }

        internal static bool SameMethodSet(MethodBase[] left, MethodBase[] right)
        {
            if (left == null || right == null || left.Length != right.Length) return false;
            for (int index = 0; index < left.Length; index++)
            {
                bool found = false;
                for (int rightIndex = 0; rightIndex < right.Length; rightIndex++)
                    if (left[index].Equals(right[rightIndex])) { found = true; break; }
                if (!found) return false;
            }
            return true;
        }

        internal static MethodBase[] ComposeExecutedMethods(
            MethodBase[] trustedEngineMethods, ProfilePin[] pins)
        {
            if (pins == null || trustedEngineMethods == null ||
                trustedEngineMethods.Length != 2)
                return null;
            MethodBase balanceBaseCctor = typeof(GameBalanceBase).TypeInitializer;
            MethodBase balanceCctor = typeof(GameBalance).TypeInitializer;
            MethodBase sinsCctor = typeof(Sins).TypeInitializer;
            MethodBase lazyCctor = typeof(LazyConsts).TypeInitializer;
            MethodBase itemDefinitionCctor = typeof(ItemDefinition).TypeInitializer;
            MethodBase smartExpressionCctor = typeof(SmartExpression).TypeInitializer;
            MethodBase unityObjectCctor = typeof(UnityEngine.Object).TypeInitializer;
            MethodBase vector2Cctor = typeof(Vector2).TypeInitializer;
            MethodBase itemDefinitionCtor = typeof(ItemDefinition).GetConstructor(
                DeclaredInstance, null, Type.EmptyTypes, null);
            MethodBase balanceObjectCtor = typeof(BalanceBaseObject).GetConstructor(
                DeclaredInstance, null, Type.EmptyTypes, null);
            MethodBase gameResCtor = typeof(GameRes).GetConstructor(
                DeclaredInstance, null, Type.EmptyTypes, null);
            PropertyInfo versionProperty = typeof(LazyConsts).GetProperty("VERSION",
                DeclaredStatic);
            MethodBase versionGetter = versionProperty?.GetGetMethod(true);
            MethodBase vectorConstructor = trustedEngineMethods[0];
            MethodBase clamp01 = trustedEngineMethods[1];
            if (balanceBaseCctor == null || balanceCctor == null || sinsCctor == null ||
                lazyCctor == null || itemDefinitionCctor == null ||
                smartExpressionCctor == null || versionGetter == null ||
                unityObjectCctor == null || vector2Cctor == null ||
                itemDefinitionCtor == null || balanceObjectCtor == null || gameResCtor == null ||
                vectorConstructor == null || vectorConstructor.DeclaringType != typeof(Vector2) ||
                vectorConstructor.Name != ".ctor" ||
                !ParametersEqual(vectorConstructor, typeof(float), typeof(float)) ||
                clamp01 == null || clamp01.DeclaringType != typeof(Mathf) ||
                clamp01.Name != "Clamp01" ||
                !ParametersEqual(clamp01, typeof(float)) ||
                !ContainsPin(pins, balanceBaseCctor) || !ContainsPin(pins, balanceCctor) ||
                !ContainsPin(pins, sinsCctor) || !ContainsPin(pins, lazyCctor) ||
                !ContainsPin(pins, itemDefinitionCctor) ||
                !ContainsPin(pins, smartExpressionCctor) ||
                !ContainsPin(pins, unityObjectCctor) ||
                !ContainsPin(pins, vector2Cctor) ||
                !ContainsPin(pins, versionGetter) ||
                !ContainsPin(pins, vectorConstructor) ||
                !ContainsPin(pins, itemDefinitionCtor) ||
                !ContainsPin(pins, balanceObjectCtor) ||
                !ContainsPin(pins, gameResCtor))
                return null;

            // The runtime may run beforefieldinit bodies earlier than their
            // first apparent use. Admit the complete finite native/Unity
            // initializer and constructor closure: native static defaults,
            // active balance field access, ItemDefinition's default catalog
            // record construction chain, and both Unity Object/Vector2 static
            // initializers plus Vector2's value constructor. This cold-process
            // closure includes reviewed static default writes (for example
            // SmartExpression.equatings); it is not claimed to be mutation-free.
            // Item/GameRes/SmartExpression instance constructors and all
            // personal setters are pinned semantic evidence but intentionally
            // are not executed for the owned private shells.
            var methods = new MethodBase[13];
            int count = 0;
            AddUniqueMethod(methods, ref count, balanceBaseCctor);
            AddUniqueMethod(methods, ref count, balanceCctor);
            AddUniqueMethod(methods, ref count, sinsCctor);
            AddUniqueMethod(methods, ref count, lazyCctor);
            AddUniqueMethod(methods, ref count, itemDefinitionCctor);
            AddUniqueMethod(methods, ref count, smartExpressionCctor);
            AddUniqueMethod(methods, ref count, unityObjectCctor);
            AddUniqueMethod(methods, ref count, vector2Cctor);
            AddUniqueMethod(methods, ref count, versionGetter);
            AddUniqueMethod(methods, ref count, vectorConstructor);
            AddUniqueMethod(methods, ref count, itemDefinitionCtor);
            AddUniqueMethod(methods, ref count, balanceObjectCtor);
            AddUniqueMethod(methods, ref count, gameResCtor);
            if (count != methods.Length) return null;
            Array.Resize(ref methods, count);
            return methods;
        }

        private static bool ParametersEqual(MethodBase method, params Type[] expected)
        {
            ParameterInfo[] parameters = method.GetParameters();
            if (parameters.Length != expected.Length) return false;
            for (int index = 0; index < parameters.Length; index++)
                if (parameters[index].ParameterType != expected[index]) return false;
            return true;
        }

        private static bool ContainsPin(ProfilePin[] pins, MethodBase method)
        {
            if (pins == null || method == null) return false;
            for (int index = 0; index < pins.Length; index++)
                if (pins[index] != null && pins[index].Method.Equals(method)) return true;
            return false;
        }

    }
}
