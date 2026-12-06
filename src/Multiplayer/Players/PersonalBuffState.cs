using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Multiplayer.Ownership;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Replaces the derived resource overlay produced by a character's active
    /// buffs without replacing any non-buff residual stored in the same GameRes
    /// scalar.
    /// </summary>
    internal static class PersonalBuffState
    {
        private const int MaxBuffCount = 64;
        private const int MaxAtomsPerDefinition = 64;
        private const int MaxDefinitions = 4096;
        private const float MaxBuffScalarMagnitude = 1000000000f;
        internal const float MaxBuffTimeMagnitude = 1000000000f;
        private const float MaxBuffTickPeriod = 1000000f;
        private const int MaxBuffExpressionLength = 128;
        private const int MaxCachedDefinitionSignatures = 128;
        private static readonly object DefinitionSignatureCacheLock = new object();
        private static readonly Dictionary<BuffDefinition, CachedDefinitionSignature>
            DefinitionSignatureCache = new Dictionary<BuffDefinition, CachedDefinitionSignature>(
                new BuffDefinitionReferenceComparer());
        private static int definitionFingerprintHashCount;
        private static readonly Dictionary<string, string> AuditedBuffDefinitionFingerprints =
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                { "buff_plant", "db7166ec48a0946807c0626929b0386bd993279a663959cedd00ce17fdd5b70b" },
                { "buff_sins", "83731b81fdb997b9d8c649bc8cb2d4c290a03e59c347647498b6b353140bb10c" },
                { "buff_skull", "fe2cfe6e486f0f47fa7f0d31bcba49b6f8ba93b8de9101c318758e5bc2776b28" },
                { "buff_pen", "47a5e63ada2ded5daa2e25f0dfd1a327d935db7cbd5ab9a62afbf762fc90ac6f" },
                { "buff_star", "5e98cd01e68089724050cac3ee44c9fbb2c2956a6d424f76bbc8f4b4b9c46075" },
                { "buff_sword", "3a2a0404d9e784878086c5a20eb2279649fe5a826b93802ac3db5a0c17800c44" },
                { "buff_shield", "a67d43cfe0699e299d5775a16ea78c35ca3d430891dfddafe82243f8600a9742" },
                { "poison", "8b6ccd979ecc7a989fabaaae31bb0b4c2fc3ede7b41e29a5b104878f7bcfe374" },
                { "poison_2", "e6b289b431bac495993d8ed687d004d77f26fccecf40cd1ba973234e9714b5b9" },
                { "buff_garlic_poison", "49d8fc80b1ba55f1408940f52f9ac626b8d33d8dbfefa3c3529d1e26a8cc6457" },
                { "buff_pot_damage", "234248828a42d9e887a597ac67a24e7c554343e0e92b9c16cec948f0b4d45e47" },
                { "buff_pot_berserk_damage", "6c9eb4c42bec750355918cd9e06aee0ed63ac7a8c3f3336a791a220979f40923" },
                { "buff_pot_berserk_poison", "7e191997588991c54d49f6625af35bad7657b85af44acc84641a95506517228c" },
                { "buff_pot_armor", "dc3cdf6d37245fdf7820d1e8101851149924e7c13ce086b73e26a1d7554510db" },
                { "buff_pot_heal_long", "5ac8579e3934a541cef3c74437377f439117dc78bae32fbe32cd98582e8f7f76" },
                { "buff_pot_appetite", "703e860d77f75d4d7f4ffb31b2eceea37f806ac663b23af3f653f2dabce5be55" },
                { "buff_pot_speed", "848337313b4e92734685d46d6ae9babb18e9c70c5e33453cfe459c4dbeaac1a0" },
                { "buff_tired", "457afeefd89b29969b3edf26824a3bab720682a449587ff20e7162b0ee23a5c0" },
                { "buff_tired_tech", "2b34ade34b1a4ff0a6db21a6949c9abc44000b16d7543c495b12441367b37103" },
                { "buff_fishing", "d88f4f586ff41c6f216dc418f60da2a377ce6e50f5ab7ddb5d551b0731ab3dff" },
                { "buff_fishing2", "7ed363893ffc7a92101b2893d70334d1f4a0a09dae2608c1ca35a8eaf7580f37" },
                { "buff_survay", "cedae1b4e5dd8d4c001dee8273265f07baa63e42440cf94d21d184caa200b32e" },
                { "buff_beer", "07a62cf661df942e211fed8fd1364eba7bad46b30ea1a13dc312757226b3291d" },
                { "buff_hardwork", "b256a030fc33874f0eb388475d33d3d23e618ed0adeb650456a97651c1a4ce51" },
                { "buff_longtimer", "1527b2cb8af2dab493714c33d7f665404d94cd8a725e0cc8b38a4da2bc520a92" },
                { "buff_sleep", "dd681de07cea95ea0627ba3a5a1f68e9ed5d6b1e99006bf6d955d36912eb90b3" },
                { "buff_cleancut", "3f9192b26abf1bec3b1e6deef945fb6312c570a027f859f4ee1e9f18c5253e66" },
                { "buff_pen_food", "2efd9347bee8fa2a3e4c5b029018870e950505b5158df256c42bd215a6309d96" },
                { "buff_star_food", "824d082ed7979eef749413164f7bc62677b5fd842f72ba0201c0dc712a78fbee" },
                { "buff_sword_food", "bcc5cc667bf1e20b26c7a687e34cbc413c0db39ea9f41463ddf6a3cf73f7ec2e" },
                { "buff_shield_food", "d1482ec1ff3009633f3623e2dc2d0d5bc8376b58dab1f938feaad18db3ab1800" },
                { "buff_dlc_refugee_persistence", "4d33aac8e922640322801a92bebd1d8bffd120b3ed491959e90e6d59ff73ea1f" },
                { "buff_sin_shard", "9c72c7bd23bf54ccb67d4f7e53065c5ca416d0049442da5258222a8877ba34b5" },
                { "buff_gp_increase", "dcfc6aad092fadf64dccea69aeb0816fd028e9636c9d2d7978c59e6c205d22c6" }
            };

        internal static int DefinitionFingerprintHashCount =>
            Interlocked.CompareExchange(ref definitionFingerprintHashCount, 0, 0);

        private sealed class CachedDefinitionSignature
        {
            internal readonly GameBalance Balance;
            internal readonly List<BuffDefinition> Catalog;
            internal readonly BuffDefinitionSignature Signature;

            internal CachedDefinitionSignature(GameBalance balance,
                List<BuffDefinition> catalog, BuffDefinitionSignature signature)
            {
                Balance = balance;
                Catalog = catalog;
                Signature = signature;
            }
        }

        private sealed class BuffDefinitionReferenceComparer : IEqualityComparer<BuffDefinition>
        {
            public bool Equals(BuffDefinition left, BuffDefinition right)
                => ReferenceEquals(left, right);

            public int GetHashCode(BuffDefinition value)
                => value == null ? 0 : System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(value);
        }

        private static bool TryCaptureDefinitionSignature(
            BuffDefinition definition,
            out BuffDefinitionSignature signature)
        {
            signature = null;
            GameBalance balance = GameBalance.me;
            List<BuffDefinition> catalog = balance?.buffs_data;
            if (definition == null || balance == null || catalog == null)
                return false;

            lock (DefinitionSignatureCacheLock)
            {
                if (DefinitionSignatureCache.TryGetValue(definition,
                        out CachedDefinitionSignature cached))
                {
                    if (ReferenceEquals(cached.Balance, balance) &&
                        ReferenceEquals(cached.Catalog, catalog) &&
                        cached.Signature.IsStillCurrent())
                    {
                        signature = cached.Signature;
                        return true;
                    }
                    DefinitionSignatureCache.Remove(definition);
                }
            }

            if (!BuffDefinitionSignature.TryCaptureFresh(definition,
                    out BuffDefinitionSignature admitted))
                return false;

            lock (DefinitionSignatureCacheLock)
            {
                if (DefinitionSignatureCache.Count >= MaxCachedDefinitionSignatures)
                    DefinitionSignatureCache.Clear();
                DefinitionSignatureCache[definition] =
                    new CachedDefinitionSignature(balance, catalog, admitted);
            }
            signature = admitted;
            return true;
        }
        private static readonly FieldInfo PlayerBuffTickTimeField =
            typeof(PlayerBuff).GetField(
                "_tick_time",
                BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo BalanceInstanceField =
            typeof(GameBalance).GetField("_instance",
                BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
        private static readonly FieldInfo GameResTypesField =
            typeof(GameRes).GetField("_res_type",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
        private static readonly FieldInfo GameResValuesField =
            typeof(GameRes).GetField("_res_v",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
        private static readonly FieldInfo GameResHealthField =
            typeof(GameRes).GetField("_hp",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
        private static readonly FieldInfo GameResProgressField =
            typeof(GameRes).GetField("_progress",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
        private static readonly FieldInfo GameResMoneyField =
            typeof(GameRes).GetField("_money",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
        private static readonly FieldInfo GameResDurabilityField =
            typeof(GameRes).GetField("_durability",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
        private static readonly FieldInfo ItemParamsField =
            typeof(Item).GetField("_params",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);

        internal sealed class PersonalBuffContributionCapture
        {
            private readonly GameBalance balance;
            private readonly List<BuffDefinition> sourceCatalog;
            private readonly BuffDefinition[] catalog;
            private readonly string[] catalogIds;
            private readonly IList<PlayerBuff> sourceBuffs;
            private readonly PlayerBuff[] buffs;
            private readonly string[] buffIds;
            private readonly float[] endTimes;
            private readonly float[] tickTimes;
            private readonly BuffDefinitionSignature[] definitions;
            internal readonly Dictionary<string, float> contributions;

            private PersonalBuffContributionCapture(
                GameBalance balance,
                List<BuffDefinition> sourceCatalog,
                BuffDefinition[] catalog,
                string[] catalogIds,
                IList<PlayerBuff> sourceBuffs,
                PlayerBuff[] buffs,
                string[] buffIds,
                float[] endTimes,
                float[] tickTimes,
                BuffDefinitionSignature[] definitions,
                Dictionary<string, float> contributions)
            {
                this.balance = balance;
                this.sourceCatalog = sourceCatalog;
                this.catalog = catalog;
                this.catalogIds = catalogIds;
                this.sourceBuffs = sourceBuffs;
                this.buffs = buffs;
                this.buffIds = buffIds;
                this.endTimes = endTimes;
                this.tickTimes = tickTimes;
                this.definitions = definitions;
                this.contributions = contributions;
            }

            internal float GetContribution(string key)
            {
                if (key != null && contributions.TryGetValue(key, out float value))
                    return value;
                return 0f;
            }

            internal string[] CopyContributionKeys()
            {
                var result = new string[contributions.Count];
                contributions.Keys.CopyTo(result, 0);
                return result;
            }

            internal bool ContainsBuff(PlayerBuff candidate)
            {
                if (candidate == null) return false;
                for (int index = 0; index < buffs.Length; index++)
                    if (ReferenceEquals(buffs[index], candidate)) return true;
                return false;
            }

            internal bool TryGetTickData(PlayerBuff candidate,
                out float tickPeriod, out string tickExpression)
            {
                tickPeriod = 0f;
                tickExpression = null;
                if (candidate == null) return false;
                for (int index = 0; index < buffs.Length; index++)
                {
                    if (!ReferenceEquals(buffs[index], candidate)) continue;
                    tickPeriod = definitions[index].TickPeriod;
                    tickExpression = definitions[index].TickExpression;
                    return true;
                }
                return false;
            }

            internal bool IsStillCurrent(bool checkNativeLookups)
            {
                return IsStillCurrent(checkNativeLookups, null, 0f);
            }

            internal bool IsStillCurrentAfterTick(bool checkNativeLookups,
                PlayerBuff advancedBuff, float advancedTickTime)
            {
                return advancedBuff != null &&
                    IsStillCurrent(checkNativeLookups, advancedBuff,
                        advancedTickTime);
            }

            private bool IsStillCurrent(bool checkNativeLookups,
                PlayerBuff advancedBuff, float advancedTickTime)
            {
                try
                {
                    if (!ReferenceEquals(ReadBalanceInstance(), balance) ||
                        !ReferenceEquals(balance.buffs_data, sourceCatalog) ||
                        sourceCatalog == null || sourceCatalog.Count != catalog.Length ||
                        sourceBuffs == null || sourceBuffs.Count != buffs.Length)
                        return false;
                    for (int index = 0; index < catalog.Length; index++)
                        if (!ReferenceEquals(sourceCatalog[index], catalog[index]) ||
                            !string.Equals(catalog[index]?.id, catalogIds[index],
                                StringComparison.Ordinal))
                            return false;

                    for (int index = 0; index < buffs.Length; index++)
                    {
                        if (!ReferenceEquals(sourceBuffs[index], buffs[index]) ||
                            !string.Equals(buffs[index]?.buff_id, buffIds[index],
                                StringComparison.Ordinal) ||
                            !SameFloatBits(buffs[index].end_time, endTimes[index]) ||
                            !TryReadTickTime(buffs[index], out float tickTime) ||
                            !SameFloatBits(tickTime,
                                ReferenceEquals(buffs[index], advancedBuff)
                                    ? advancedTickTime
                                    : tickTimes[index]))
                            return false;
                        if (checkNativeLookups && !ReferenceEquals(
                                balance.GetData<BuffDefinition>(buffIds[index]),
                                definitions[index].Definition))
                            return false;
                        if (!definitions[index].IsStillCurrent()) return false;
                    }
                    return ReferenceEquals(ReadBalanceInstance(), balance) &&
                        ReferenceEquals(balance.buffs_data, sourceCatalog);
                }
                catch (Exception)
                {
                    return false;
                }
            }

            internal static PersonalBuffContributionCapture Create(
                GameBalance balance, List<BuffDefinition> sourceCatalog,
                BuffDefinition[] catalog, string[] catalogIds,
                IList<PlayerBuff> sourceBuffs, PlayerBuff[] buffs,
                string[] buffIds, float[] endTimes, float[] tickTimes,
                BuffDefinitionSignature[] definitions,
                Dictionary<string, float> contributions)
            {
                return new PersonalBuffContributionCapture(balance,
                    sourceCatalog, catalog, catalogIds, sourceBuffs, buffs,
                    buffIds, endTimes, tickTimes, definitions, contributions);
            }
        }

        internal sealed class BuffDefinitionCatalogCapture
        {
            private readonly GameBalance balance;
            private readonly List<BuffDefinition> sourceCatalog;
            private readonly BuffDefinition[] catalog;
            private readonly string[] catalogIds;
            private readonly BuffDefinitionSignature[] definitions;
            private readonly GameResAtom[][] conditionAtoms;
            private readonly bool[] hasConditions;

            private BuffDefinitionCatalogCapture(GameBalance balance,
                List<BuffDefinition> sourceCatalog, BuffDefinition[] catalog,
                string[] catalogIds, BuffDefinitionSignature[] definitions,
                GameResAtom[][] conditionAtoms, bool[] hasConditions)
            {
                this.balance = balance;
                this.sourceCatalog = sourceCatalog;
                this.catalog = catalog;
                this.catalogIds = catalogIds;
                this.definitions = definitions;
                this.conditionAtoms = conditionAtoms;
                this.hasConditions = hasConditions;
            }

            internal int Count => catalog.Length;
            internal BuffDefinition GetDefinition(int index) => catalog[index];
            internal bool HasConditions(int index) => hasConditions[index];
            internal GameResAtom[] GetConditionAtoms(int index)
                => (GameResAtom[])conditionAtoms[index].Clone();

            internal bool IsStillCurrent(bool checkNativeLookups)
            {
                try
                {
                    if (!ReferenceEquals(ReadBalanceInstance(), balance) ||
                        !ReferenceEquals(balance.buffs_data, sourceCatalog) ||
                        sourceCatalog == null || sourceCatalog.Count != catalog.Length)
                        return false;
                    for (int index = 0; index < catalog.Length; index++)
                    {
                        if (!ReferenceEquals(sourceCatalog[index], catalog[index]) ||
                            !string.Equals(catalog[index]?.id, catalogIds[index],
                                StringComparison.Ordinal) ||
                            !definitions[index].IsStillCurrent() ||
                            (checkNativeLookups && !ReferenceEquals(
                                balance.GetData<BuffDefinition>(catalogIds[index]),
                                catalog[index])))
                            return false;
                    }
                    return ReferenceEquals(ReadBalanceInstance(), balance) &&
                        ReferenceEquals(balance.buffs_data, sourceCatalog);
                }
                catch (Exception)
                {
                    return false;
                }
            }

            internal static BuffDefinitionCatalogCapture Create(
                GameBalance balance, List<BuffDefinition> sourceCatalog,
                BuffDefinition[] catalog, string[] catalogIds,
                BuffDefinitionSignature[] definitions,
                GameResAtom[][] conditionAtoms, bool[] hasConditions)
            {
                return new BuffDefinitionCatalogCapture(balance, sourceCatalog,
                    catalog, catalogIds, definitions, conditionAtoms,
                    hasConditions);
            }
        }

        internal sealed class BuffDefinitionProducerCapture
        {
            private readonly GameBalance balance;
            private readonly List<BuffDefinition> sourceCatalog;
            private readonly BuffDefinition[] catalog;
            private readonly string[] catalogIds;
            private readonly BuffDefinitionSignature definitionSignature;

            internal BuffDefinition Definition { get; }
            internal BuffDefinition.BuffOverlayType OverlayType =>
                (BuffDefinition.BuffOverlayType)definitionSignature.OverlayType;

            private BuffDefinitionProducerCapture(
                GameBalance balance,
                List<BuffDefinition> sourceCatalog,
                BuffDefinition[] catalog,
                string[] catalogIds,
                BuffDefinition definition,
                BuffDefinitionSignature definitionSignature)
            {
                this.balance = balance;
                this.sourceCatalog = sourceCatalog;
                this.catalog = catalog;
                this.catalogIds = catalogIds;
                Definition = definition;
                this.definitionSignature = definitionSignature;
            }

            internal bool IsStillCurrent(bool checkNativeLookups)
            {
                try
                {
                    if (!ReferenceEquals(ReadBalanceInstance(), balance) ||
                        !ReferenceEquals(balance.buffs_data, sourceCatalog) ||
                        sourceCatalog == null || sourceCatalog.Count != catalog.Length)
                        return false;
                    for (int index = 0; index < catalog.Length; index++)
                        if (!ReferenceEquals(sourceCatalog[index], catalog[index]) ||
                            !string.Equals(catalog[index]?.id, catalogIds[index],
                                StringComparison.Ordinal))
                            return false;
                    if (checkNativeLookups &&
                        (!ReferenceEquals(GameBalance.me, balance) ||
                         !ReferenceEquals(balance.GetData<BuffDefinition>(Definition.id),
                             Definition)))
                        return false;
                    return ReferenceEquals(ReadBalanceInstance(), balance) &&
                        ReferenceEquals(balance.buffs_data, sourceCatalog) &&
                        definitionSignature.IsStillCurrent();
                }
                catch (Exception)
                {
                    return false;
                }
            }

            internal static BuffDefinitionProducerCapture Create(
                GameBalance balance,
                List<BuffDefinition> sourceCatalog,
                BuffDefinition[] catalog,
                string[] catalogIds,
                BuffDefinition definition,
                BuffDefinitionSignature signature)
            {
                return new BuffDefinitionProducerCapture(balance, sourceCatalog,
                    catalog, catalogIds, definition, signature);
            }
        }

        internal sealed class BuffDefinitionSignature
        {
            internal readonly string Id;
            internal readonly BuffDefinition Definition;
            internal int OverlayType => overlayType;
            internal string TickExpression => tick.Raw;
            internal float TickPeriod => tickPeriod;
            private readonly GameResSignature resources;
            private readonly GameResSignature conditions;
            private readonly ExpressionSignature length;
            private readonly ExpressionSignature start;
            private readonly ExpressionSignature finish;
            private readonly ExpressionSignature tick;
            private readonly float tickPeriod;
            private readonly int overlayType;
            private readonly bool isHidden;
            private readonly bool doNotShowTimer;
            private readonly string customIcon;
            private readonly float craftQuality;
            private readonly string auditedFingerprint;

            private BuffDefinitionSignature(BuffDefinition definition,
                GameResSignature resources, GameResSignature conditions,
                ExpressionSignature length, ExpressionSignature start,
                ExpressionSignature finish, ExpressionSignature tick,
                string auditedFingerprint)
            {
                Definition = definition;
                Id = definition.id;
                this.resources = resources;
                this.conditions = conditions;
                this.length = length;
                this.start = start;
                this.finish = finish;
                this.tick = tick;
                tickPeriod = definition.tick_period;
                overlayType = (int)definition.overlay_type;
                isHidden = definition.is_hidden;
                doNotShowTimer = definition.do_not_show_timer;
                customIcon = definition.custom_icon ?? string.Empty;
                craftQuality = definition.craft_q;
                this.auditedFingerprint = auditedFingerprint;
            }

            internal static bool TryCaptureFresh(BuffDefinition definition,
                out BuffDefinitionSignature signature)
            {
                signature = null;
                if (definition == null || string.IsNullOrEmpty(definition.id) ||
                    definition.res == null || definition.condition_player_res == null ||
                    !IsFinite(definition.tick_period) || definition.tick_period < 0f ||
                    definition.tick_period > MaxBuffTickPeriod ||
                    ((int)definition.overlay_type != 0 &&
                     (int)definition.overlay_type != 1) ||
                    !GameResSignature.TryCapture(definition.res,
                        out GameResSignature resources) ||
                    !GameResSignature.TryCapture(definition.condition_player_res,
                        out GameResSignature conditions) ||
                    !ExpressionSignature.TryCapture(definition.length,
                        out ExpressionSignature length) ||
                    !ExpressionSignature.TryCapture(definition.se_start,
                        out ExpressionSignature start) ||
                    !ExpressionSignature.TryCapture(definition.se_finish,
                        out ExpressionSignature finish) ||
                    !ExpressionSignature.TryCapture(definition.se_tick,
                        out ExpressionSignature tick))
                    return false;

                var candidate = new BuffDefinitionSignature(definition, resources,
                    conditions, length, start, finish, tick, string.Empty);
                string fingerprint = candidate.ComputeFingerprint();
                if (!AuditedBuffDefinitionFingerprints.TryGetValue(
                        candidate.Id, out string approvedFingerprint) ||
                    !string.Equals(fingerprint, approvedFingerprint,
                        StringComparison.Ordinal))
                    return false;
                signature = new BuffDefinitionSignature(definition, resources,
                    conditions, length, start, finish, tick, fingerprint);
                return signature.IsStillCurrent();
            }

            internal bool TryGetConditionAtoms(out GameResAtom[] atoms,
                out bool hasConditions)
            {
                return conditions.TryGetConditionAtoms(out atoms,
                    out hasConditions);
            }

            internal bool IsStillCurrent()
            {
                try
                {
                    return string.Equals(Definition.id, Id, StringComparison.Ordinal) &&
                        SameFloatBits(Definition.tick_period, tickPeriod) &&
                        (int)Definition.overlay_type == overlayType &&
                        Definition.is_hidden == isHidden &&
                        Definition.do_not_show_timer == doNotShowTimer &&
                        string.Equals(Definition.custom_icon ?? string.Empty,
                            customIcon, StringComparison.Ordinal) &&
                        SameFloatBits(Definition.craft_q, craftQuality) &&
                        resources.IsStillCurrent(Definition.res) &&
                        conditions.IsStillCurrent(Definition.condition_player_res) &&
                        length.IsStillCurrent(Definition.length) &&
                        start.IsStillCurrent(Definition.se_start) &&
                        finish.IsStillCurrent(Definition.se_finish) &&
                        tick.IsStillCurrent(Definition.se_tick);
                }
                catch (Exception)
                {
                    return false;
                }
            }

            private string ComputeFingerprint()
            {
                Interlocked.Increment(ref definitionFingerprintHashCount);
                var builder = new StringBuilder(512);
                AppendCanonicalText(builder, Id);
                AppendCanonicalBool(builder, isHidden);
                resources.AppendCanonical(builder);
                length.AppendCanonical(builder);
                AppendCanonicalBool(builder, doNotShowTimer);
                AppendCanonicalFloat(builder, tickPeriod);
                start.AppendCanonical(builder);
                finish.AppendCanonical(builder);
                tick.AppendCanonical(builder);
                AppendCanonicalText(builder, customIcon);
                conditions.AppendCanonical(builder);
                AppendCanonicalFloat(builder, craftQuality);
                builder.Append(overlayType.ToString(
                    CultureInfo.InvariantCulture)).Append(';');
                using (SHA256 hash = SHA256.Create())
                {
                    byte[] digest = hash.ComputeHash(
                        Encoding.UTF8.GetBytes(builder.ToString()));
                    var hex = new StringBuilder(digest.Length * 2);
                    for (int index = 0; index < digest.Length; index++)
                        hex.Append(digest[index].ToString("x2",
                            CultureInfo.InvariantCulture));
                    return hex.ToString();
                }
            }
        }

        private sealed class GameResSignature
        {
            private readonly GameRes target;
            internal readonly List<string> sourceTypes;
            internal readonly List<float> sourceValues;
            internal readonly string[] types;
            internal readonly float[] values;
            internal readonly float hp;
            internal readonly float progress;
            internal readonly float money;
            internal readonly float durability;

            private GameResSignature(GameRes target, List<string> sourceTypes,
                List<float> sourceValues, string[] types, float[] values)
            {
                this.target = target;
                this.sourceTypes = sourceTypes;
                this.sourceValues = sourceValues;
                this.types = types;
                this.values = values;
                hp = ReadFloat(GameResHealthField, target);
                progress = ReadFloat(GameResProgressField, target);
                money = ReadFloat(GameResMoneyField, target);
                durability = ReadFloat(GameResDurabilityField, target);
            }

            internal static bool TryCapture(GameRes target,
                out GameResSignature signature)
            {
                signature = null;
                try
                {
                    var sourceTypes = GameResTypesField?.GetValue(target) as List<string>;
                    var sourceValues = GameResValuesField?.GetValue(target) as List<float>;
                    if (target == null || sourceTypes == null || sourceValues == null ||
                        sourceTypes.Count != sourceValues.Count || sourceTypes.Count > 4096 ||
                        GameResHealthField?.FieldType != typeof(float) ||
                        GameResProgressField?.FieldType != typeof(float) ||
                        GameResMoneyField?.FieldType != typeof(float) ||
                        GameResDurabilityField?.FieldType != typeof(float))
                        return false;
                    var types = sourceTypes.ToArray();
                    var values = sourceValues.ToArray();
                    var candidate = new GameResSignature(target, sourceTypes,
                        sourceValues, types, values);
                    if (!candidate.IsStillCurrent(target)) return false;
                    signature = candidate;
                    return true;
                }
                catch (Exception)
                {
                    return false;
                }
            }

            internal bool IsStillCurrent(GameRes candidate)
            {
                try
                {
                    if (!ReferenceEquals(candidate, target) ||
                        !ReferenceEquals(GameResTypesField?.GetValue(target), sourceTypes) ||
                        !ReferenceEquals(GameResValuesField?.GetValue(target), sourceValues) ||
                        sourceTypes == null || sourceValues == null ||
                        sourceTypes.Count != types.Length || sourceValues.Count != values.Length)
                        return false;
                    for (int index = 0; index < types.Length; index++)
                        if (!string.Equals(sourceTypes[index], types[index], StringComparison.Ordinal) ||
                            !SameFloatBits(sourceValues[index], values[index]))
                            return false;
                    return SameFloatBits(ReadFloat(GameResHealthField, target), hp) &&
                        SameFloatBits(ReadFloat(GameResProgressField, target), progress) &&
                        SameFloatBits(ReadFloat(GameResMoneyField, target), money) &&
                        SameFloatBits(ReadFloat(GameResDurabilityField, target), durability);
                }
                catch (Exception)
                {
                    return false;
                }
            }

            internal bool TryGetValue(string key, out float value)
            {
                value = 0f;
                int match = -1;
                for (int index = 0; index < types.Length; index++)
                {
                    if (!string.Equals(types[index], key, StringComparison.Ordinal))
                        continue;
                    if (match >= 0)
                        return false;
                    match = index;
                }
                if (match >= 0) value = values[match];
                return true;
            }

            internal void AppendCanonical(StringBuilder builder)
            {
                builder.Append(types.Length.ToString(
                    CultureInfo.InvariantCulture)).Append(';');
                for (int index = 0; index < types.Length; index++)
                {
                    AppendCanonicalText(builder, types[index]);
                    AppendCanonicalFloat(builder, values[index]);
                }
                AppendCanonicalFloat(builder, hp);
                AppendCanonicalFloat(builder, progress);
                AppendCanonicalFloat(builder, money);
                AppendCanonicalFloat(builder, durability);
            }

            internal bool TryGetConditionAtoms(out GameResAtom[] atoms,
                out bool hasConditions)
            {
                atoms = null;
                hasConditions = false;
                try
                {
                    var retainedTypes = new List<int>(types.Length);
                    for (int index = 0; index < types.Length; index++)
                    {
                        float value = values[index];
                        if (!IsFinite(value) ||
                            Math.Abs((double)value) > MaxBuffScalarMagnitude ||
                            string.IsNullOrEmpty(types[index]) ||
                            types[index].Length > StateOwnershipPolicy.MaxReplicatedKeyLength)
                            return false;
                        if (Math.Abs((double)value) >= 0.0001d)
                            retainedTypes.Add(index);
                    }
                    bool nonEmpty = retainedTypes.Count > 0 ||
                        Math.Abs((double)hp) >= 0.001d ||
                        Math.Abs((double)money) >= 0.001d ||
                        Math.Abs((double)progress) >= 0.001d ||
                        Math.Abs((double)durability) >= 0.001d;
                    if (!IsFinite(hp) || !IsFinite(money) || !IsFinite(progress) ||
                        !IsFinite(durability) ||
                        Math.Abs((double)hp) > MaxBuffScalarMagnitude ||
                        Math.Abs((double)money) > MaxBuffScalarMagnitude ||
                        Math.Abs((double)progress) > MaxBuffScalarMagnitude ||
                        Math.Abs((double)durability) > MaxBuffScalarMagnitude)
                        return false;

                    var result = new List<GameResAtom>(retainedTypes.Count + 4);
                    if (nonEmpty)
                    {
                        for (int index = 0; index < retainedTypes.Count; index++)
                        {
                            int atomIndex = retainedTypes[index];
                            result.Add(new GameResAtom(types[atomIndex],
                                values[atomIndex]));
                        }
                        if (Math.Abs((double)hp) >= 0.00001d)
                            result.Add(new GameResAtom("hp", (int)hp));
                        if (Math.Abs((double)progress) >= 0.00001d)
                            result.Add(new GameResAtom("progress", progress));
                        if (Math.Abs((double)money) >= 0.00001d)
                            result.Add(new GameResAtom("money", money));
                        if (Math.Abs((double)durability) >= 0.00001d)
                            result.Add(new GameResAtom("durability", durability));
                    }
                    atoms = result.ToArray();
                    hasConditions = nonEmpty;
                    return true;
                }
                catch (Exception)
                {
                    atoms = null;
                    hasConditions = false;
                    return false;
                }
            }
        }

        private sealed class ExpressionSignature
        {
            private static readonly FieldInfo ExpressionTextField =
                typeof(SmartExpression).GetField("_expression",
                    BindingFlags.Instance | BindingFlags.NonPublic);
            private static readonly FieldInfo SimplifiedField =
                typeof(SmartExpression).GetField("_simplified",
                    BindingFlags.Instance | BindingFlags.NonPublic);
            private static readonly FieldInfo SimplifiedFloatField =
                typeof(SmartExpression).GetField("_simpified_float",
                    BindingFlags.Instance | BindingFlags.NonPublic);
            private static readonly FieldInfo DefaultValueField =
                typeof(SmartExpression).GetField("default_value",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

            private readonly SmartExpression target;
            private readonly string raw;
            private readonly bool simplified;
            private readonly float simplifiedFloat;
            private readonly float defaultValue;
            internal string Raw => raw;

            private ExpressionSignature(SmartExpression target, string raw,
                bool simplified, float simplifiedFloat, float defaultValue)
            {
                this.target = target;
                this.raw = raw;
                this.simplified = simplified;
                this.simplifiedFloat = simplifiedFloat;
                this.defaultValue = defaultValue;
            }

            internal static bool TryCapture(SmartExpression target,
                out ExpressionSignature signature)
            {
                signature = null;
                if (target == null || ExpressionTextField?.FieldType != typeof(string) ||
                    SimplifiedField?.FieldType != typeof(bool) ||
                    SimplifiedFloatField?.FieldType != typeof(float) ||
                    DefaultValueField?.FieldType != typeof(float))
                    return false;
                try
                {
                    string raw = target.GetRawExpressionString() ?? string.Empty;
                    if (raw.Length > MaxBuffExpressionLength) return false;
                    var candidate = new ExpressionSignature(target, raw,
                        (bool)SimplifiedField.GetValue(target),
                        (float)SimplifiedFloatField.GetValue(target),
                        (float)DefaultValueField.GetValue(target));
                    if (!candidate.IsStillCurrent(target)) return false;
                    signature = candidate;
                    return true;
                }
                catch (Exception)
                {
                    return false;
                }
            }

            internal bool IsStillCurrent(SmartExpression candidate)
            {
                try
                {
                    return ReferenceEquals(candidate, target) &&
                        string.Equals((string)ExpressionTextField.GetValue(target), raw,
                            StringComparison.Ordinal) &&
                        (bool)SimplifiedField.GetValue(target) == simplified &&
                        SameFloatBits((float)SimplifiedFloatField.GetValue(target), simplifiedFloat) &&
                        SameFloatBits((float)DefaultValueField.GetValue(target), defaultValue);
                }
                catch (Exception)
                {
                    return false;
                }
            }

            internal void AppendCanonical(StringBuilder builder)
            {
                AppendCanonicalText(builder, raw);
                AppendCanonicalBool(builder, simplified);
                AppendCanonicalFloat(builder, simplifiedFloat);
                AppendCanonicalFloat(builder, defaultValue);
            }
        }

        [StructLayout(LayoutKind.Explicit)]
        private struct FloatBitRepresentation
        {
            [FieldOffset(0)] internal float Value;
            [FieldOffset(0)] internal int Bits;
        }

        private static void AppendCanonicalText(StringBuilder builder, string value)
        {
            value = value ?? string.Empty;
            builder.Append(value.Length.ToString(CultureInfo.InvariantCulture))
                .Append(':').Append(value).Append(';');
        }

        private static void AppendCanonicalBool(StringBuilder builder, bool value)
        {
            builder.Append(value ? '1' : '0').Append(';');
        }

        private static void AppendCanonicalFloat(StringBuilder builder, float value)
        {
            var bits = new FloatBitRepresentation { Value = value };
            builder.Append(unchecked((uint)bits.Bits).ToString(
                "x8", CultureInfo.InvariantCulture)).Append(';');
        }

        public static bool IsConditionDerivedRuntimeBuff(string buffId)
        {
            return string.Equals(
                       buffId,
                       "buff_tired_tech",
                       StringComparison.Ordinal) ||
                   string.Equals(
                       buffId,
                       "buff_dlc_refugee_persistence",
                       StringComparison.Ordinal);
        }

        public static bool TryValidateBuffSet(
            IList<PlayerBuff> buffs,
            out string error)
        {
            return TryAggregateContributions(buffs, out _, out error);
        }

        /// <summary>
        /// The personal buff overlay of one mixed parameter (0 when no active buff
        /// contributes to it). Fails closed on unreadable or unsupported buff records.
        /// </summary>
        internal static bool TryGetPersonalContribution(
            IList<PlayerBuff> buffs,
            string parameter,
            out float contribution,
            out string error)
        {
            contribution = 0f;
            if (buffs == null || string.IsNullOrEmpty(parameter))
            {
                error = "active buff records are unavailable";
                return false;
            }
            if (!TryAggregateContributions(
                    buffs, out Dictionary<string, float> contributions, out error))
                return false;
            contributions.TryGetValue(parameter, out contribution);
            error = string.Empty;
            return true;
        }

        internal static bool TryCaptureContributions(
            IList<PlayerBuff> buffs,
            out PersonalBuffContributionCapture capture,
            out string error)
        {
            capture = null;
            if (buffs == null)
            {
                error = "active buff records are unavailable";
                return false;
            }
            if (!TryAggregateContributions(
                    buffs, out Dictionary<string, float> contributions, out error))
                return false;

            try
            {
                GameBalance balance = GameBalance.me;
                if (balance == null || !ReferenceEquals(ReadBalanceInstance(), balance))
                {
                    error = "native buff catalog is unavailable";
                    return false;
                }

                List<BuffDefinition> sourceCatalog = balance.buffs_data;
                if (sourceCatalog == null || sourceCatalog.Count > MaxDefinitions)
                {
                    error = "native buff catalog exceeds its supported bound";
                    return false;
                }
                BuffDefinition[] catalog = sourceCatalog.ToArray();
                string[] catalogIds = new string[catalog.Length];
                var catalogIndexes = new Dictionary<string, int>(StringComparer.Ordinal);
                for (int index = 0; index < catalog.Length; index++)
                {
                    BuffDefinition definition = catalog[index];
                    if (definition == null || string.IsNullOrEmpty(definition.id) ||
                        catalogIndexes.ContainsKey(definition.id))
                    {
                        error = "native buff catalog contains an empty or duplicate identifier";
                        return false;
                    }
                    catalogIds[index] = definition.id;
                    catalogIndexes.Add(definition.id, index);
                }

                PlayerBuff[] frozenBuffs = new PlayerBuff[buffs.Count];
                string[] ids = new string[buffs.Count];
                float[] endTimes = new float[buffs.Count];
                float[] tickTimes = new float[buffs.Count];
                var definitions = new BuffDefinitionSignature[buffs.Count];
                for (int index = 0; index < buffs.Count; index++)
                {
                    PlayerBuff buff = buffs[index];
                    string id = buff?.buff_id;
                    if (buff == null || !catalogIndexes.TryGetValue(id ?? string.Empty,
                            out int catalogIndex) ||
                        !ReferenceEquals(balance.GetData<BuffDefinition>(id),
                            catalog[catalogIndex]) ||
                        !TryCaptureDefinitionSignature(catalog[catalogIndex],
                            out definitions[index]) ||
                        !TryReadTickTime(buff, out tickTimes[index]))
                    {
                        error = "an active buff definition could not be frozen exactly";
                        return false;
                    }
                    frozenBuffs[index] = buff;
                    ids[index] = id;
                    endTimes[index] = buff.end_time;
                }

                var candidate = PersonalBuffContributionCapture.Create(
                    balance, sourceCatalog, catalog, catalogIds, buffs,
                    frozenBuffs, ids, endTimes, tickTimes, definitions,
                    contributions);
                if (!candidate.IsStillCurrent(false))
                {
                    error = "native buff definitions or active records changed during capture";
                    return false;
                }

                capture = candidate;
                error = string.Empty;
                return true;
            }
            catch (Exception)
            {
                capture = null;
                error = "native buff definitions could not be frozen";
                return false;
            }
        }

        internal static bool TryCaptureCompleteDefinitionCatalog(
            out BuffDefinitionCatalogCapture capture,
            out string error)
        {
            capture = null;
            error = "the complete native buff-definition catalog is unavailable";
            try
            {
                GameBalance balance = GameBalance.me;
                if (balance == null || !ReferenceEquals(ReadBalanceInstance(), balance))
                    return false;
                List<BuffDefinition> sourceCatalog = balance.buffs_data;
                if (sourceCatalog == null || sourceCatalog.Count > MaxDefinitions)
                {
                    error = "native buff catalog exceeds its supported bound";
                    return false;
                }

                BuffDefinition[] catalog = sourceCatalog.ToArray();
                var catalogIds = new string[catalog.Length];
                var definitions = new BuffDefinitionSignature[catalog.Length];
                var conditions = new GameResAtom[catalog.Length][];
                var hasConditions = new bool[catalog.Length];
                var uniqueIds = new HashSet<string>(StringComparer.Ordinal);
                for (int index = 0; index < catalog.Length; index++)
                {
                    BuffDefinition definition = catalog[index];
                    if (definition == null || string.IsNullOrEmpty(definition.id) ||
                        definition.id.Length > StateOwnershipPolicy.MaxReplicatedKeyLength ||
                        !uniqueIds.Add(definition.id) ||
                        !TryCaptureDefinitionSignature(definition,
                            out definitions[index]) ||
                        !definitions[index].TryGetConditionAtoms(
                            out conditions[index], out hasConditions[index]))
                    {
                        error = "native buff catalog contains an ambiguous or unsupported definition";
                        return false;
                    }
                    catalogIds[index] = definition.id;
                }

                // Native lookup methods may run Unity/game callbacks. Complete
                // every lookup before handing out the captured catalog; callers
                // perform another active authorization then a passive terminal
                // comparison before publishing any effects.
                for (int index = 0; index < catalog.Length; index++)
                    if (!ReferenceEquals(balance.GetData<BuffDefinition>(catalogIds[index]),
                            catalog[index]))
                    {
                        error = "native buff catalog lookup disagrees with its unique definition list";
                        return false;
                    }

                var candidate = BuffDefinitionCatalogCapture.Create(balance,
                    sourceCatalog, catalog, catalogIds, definitions, conditions,
                    hasConditions);
                if (!candidate.IsStillCurrent(false))
                {
                    error = "native buff catalog changed during its complete capture";
                    return false;
                }
                capture = candidate;
                error = string.Empty;
                return true;
            }
            catch (Exception)
            {
                error = "the complete native buff-definition catalog is unavailable";
                return false;
            }
        }

        internal static bool TryCaptureDefinitionForProducer(
            string buffId,
            out BuffDefinitionProducerCapture capture,
            out string error)
        {
            capture = null;
            error = "native buff producer definition could not be validated";
            if (string.IsNullOrEmpty(buffId) ||
                buffId.Length > StateOwnershipPolicy.MaxReplicatedKeyLength)
                return false;
            try
            {
                GameBalance balance = GameBalance.me;
                if (balance == null || !ReferenceEquals(ReadBalanceInstance(), balance))
                {
                    error = "native buff catalog is unavailable";
                    return false;
                }
                List<BuffDefinition> sourceCatalog = balance.buffs_data;
                if (sourceCatalog == null || sourceCatalog.Count > MaxDefinitions)
                {
                    error = "native buff catalog exceeds its supported bound";
                    return false;
                }
                BuffDefinition[] catalog = sourceCatalog.ToArray();
                string[] catalogIds = new string[catalog.Length];
                var uniqueCatalogIds = new HashSet<string>(StringComparer.Ordinal);
                BuffDefinition definition = null;
                int matches = 0;
                for (int index = 0; index < catalog.Length; index++)
                {
                    BuffDefinition entry = catalog[index];
                    if (entry == null || string.IsNullOrEmpty(entry.id))
                    {
                        error = "native buff catalog contains an empty definition";
                        return false;
                    }
                    if (!uniqueCatalogIds.Add(entry.id))
                    {
                        error = "native buff catalog contains a duplicate definition identifier";
                        return false;
                    }
                    catalogIds[index] = entry.id;
                    if (string.Equals(entry.id, buffId, StringComparison.Ordinal))
                    {
                        definition = entry;
                        matches++;
                    }
                }
                if (matches != 1 || definition == null ||
                    !ReferenceEquals(balance.GetData<BuffDefinition>(buffId), definition) ||
                    !TryCaptureDefinitionSignature(definition,
                        out BuffDefinitionSignature signature))
                {
                    error = "native buff definition is missing or ambiguous";
                    return false;
                }

                // The same exact atom/script policy used for persisted active
                // records applies before a new runtime producer is allowed.
                var probe = new List<PlayerBuff>
                {
                    new PlayerBuff { buff_id = buffId, end_time = 1f }
                };
                if (!TryAggregateContributions(probe, out _, out error))
                    return false;

                var candidate = BuffDefinitionProducerCapture.Create(
                    balance, sourceCatalog, catalog, catalogIds,
                    definition, signature);
                if (!candidate.IsStillCurrent(false))
                {
                    error = "native buff definition changed during producer preparation";
                    return false;
                }
                capture = candidate;
                error = string.Empty;
                return true;
            }
            catch (Exception)
            {
                error = "native buff producer definition could not be validated";
                return false;
            }
        }

        internal static bool TryCloneBuffRecord(
            PlayerBuff source,
            out PlayerBuff clone)
        {
            clone = null;
            if (source == null || !TryReadTickTime(source, out float tickTime) ||
                !IsValidBuffTimestamp(source.end_time) || !IsFinite(tickTime) ||
                tickTime < 0f || tickTime > MaxBuffTickPeriod)
                return false;
            try
            {
                var candidate = new PlayerBuff
                {
                    buff_id = source.buff_id,
                    end_time = source.end_time
                };
                PlayerBuffTickTimeField.SetValue(candidate, tickTime);
                if (!TryReadTickTime(candidate, out float clonedTick) ||
                    !SameFloatBits(clonedTick, tickTime))
                    return false;
                clone = candidate;
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        public static bool IsValidBuffTimestamp(float value)
        {
            return IsFinite(value) &&
                   Math.Abs((double)value) <= MaxBuffTimeMagnitude;
        }

        /// <summary>
        /// A null predicate is refused, and a throwing one counts as not current: a
        /// buff-overlay write must prove its current session before it writes.
        /// </summary>
        private static bool IsMutationCurrent(Func<bool> canMutate)
        {
            if (canMutate == null)
                return false;
            try { return canMutate(); }
            catch (Exception) { return false; }
        }

        /// <summary>
        /// Validates both complete buff sets and the resulting aggregate delta
        /// before changing target. Applying new-old leaves any perk, equipment,
        /// or base-value residual in a mixed scalar untouched.
        /// </summary>
        public static bool TryReplaceContributions(
            GameRes target,
            IList<PlayerBuff> oldBuffs,
            IList<PlayerBuff> newBuffs,
            out string error,
            Func<bool> canMutate)
        {
            if (target == null)
            {
                error = "buff overlay target is unavailable";
                return false;
            }

            // Fail closed: the overlay write needs its current-session check.
            if (!IsMutationCurrent(canMutate))
            {
                error = "buff overlay write is not current";
                return false;
            }

            if (!TryAggregateContributions(
                    oldBuffs,
                    out Dictionary<string, float> oldContributions,
                    out error) ||
                !TryAggregateContributions(
                    newBuffs,
                    out Dictionary<string, float> newContributions,
                    out error))
            {
                return false;
            }

            var affectedKeys = new HashSet<string>(
                oldContributions.Keys,
                StringComparer.Ordinal);
            affectedKeys.UnionWith(newContributions.Keys);
            var keys = new List<string>(affectedKeys);
            keys.Sort(StringComparer.Ordinal);

            var delta = new List<GameResAtom>(keys.Count);
            for (int i = 0; i < keys.Count; i++)
            {
                string key = keys[i];
                oldContributions.TryGetValue(key, out float oldValue);
                newContributions.TryGetValue(key, out float newValue);
                float currentValue = target.Get(key, 0f);
                double deltaValue = (double)newValue - oldValue;
                double resultValue = currentValue + deltaValue;
                if (!IsValidScalar(currentValue) ||
                    double.IsNaN(deltaValue) ||
                    double.IsInfinity(deltaValue) ||
                    double.IsNaN(resultValue) ||
                    double.IsInfinity(resultValue) ||
                    Math.Abs(resultValue) > MaxBuffScalarMagnitude)
                {
                    error = "buff atom '" +
                            StateOwnershipPolicy.BoundDiagnosticKey(key) +
                            "' would produce an invalid mixed value";
                    return false;
                }

                if (deltaValue != 0d)
                    delta.Add(new GameResAtom(key, (float)deltaValue));
            }

            // No mutation occurs before every old/new definition, atom, target
            // value, and final value above has passed validation.
            if (canMutate != null && !canMutate())
            {
                error = "buff overlay install authority changed during preflight";
                return false;
            }
            for (int i = 0; i < delta.Count; i++)
            {
                if (canMutate != null && !canMutate())
                {
                    error = "buff overlay install authority changed during application";
                    return false;
                }
                target.Add(delta[i]);
            }

            if (canMutate != null && !canMutate())
            {
                error = "buff overlay install authority changed after application";
                return false;
            }
            error = string.Empty;
            return true;
        }

        /// <summary>
        /// Replaces the native host effect overlay with this profile's effect
        /// set while rebuilding all eight mixed atoms from their typed campaign
        /// component, this owner's admitted residual and the newly prepared
        /// buff contribution. The final proof and publication use only pinned
        /// managed fields; GameRes setters and native callbacks are not invoked
        /// during the commit.
        /// </summary>
        internal static bool TryReplaceMixedContributions(
            Item owner,
            GameSave save,
            GameRes target,
            CampaignMixedStatValues campaign,
            PersonalMixedStatResiduals residuals,
            List<PlayerBuff> oldBuffs,
            List<PlayerBuff> newBuffs,
            Func<bool> canMutate,
            Func<bool> passiveCampaignSourcePin,
            out string error)
        {
            error = "mixed personal effect replacement could not be prepared";
            if (owner == null || save == null || target == null || campaign == null ||
                residuals == null || oldBuffs == null || newBuffs == null ||
                canMutate == null || !ReferenceEquals(save.buffs, oldBuffs) ||
                !ReferenceEquals(owner.GetParams(), target) ||
                !campaign.IsStillCurrent(false))
                return false;

            if (!TryCaptureContributions(oldBuffs,
                    out PersonalBuffContributionCapture oldCapture, out error) ||
                !TryCaptureContributions(newBuffs,
                    out PersonalBuffContributionCapture newCapture, out error) ||
                !GameResSignature.TryCapture(target,
                    out GameResSignature targetCapture))
                return false;

            var touched = new HashSet<string>(StringComparer.Ordinal);
            foreach (string key in oldCapture.contributions.Keys) touched.Add(key);
            foreach (string key in newCapture.contributions.Keys) touched.Add(key);
            for (int index = 0; index < PersonalMixedStatResiduals.Count; index++)
                touched.Add(PersonalMixedStatResiduals.GetKey(index));

            var replacementTypes = new List<string>(targetCapture.types);
            var replacementValues = new List<float>(targetCapture.values);
            var keys = new List<string>(touched);
            keys.Sort(StringComparer.Ordinal);
            for (int index = 0; index < keys.Count; index++)
            {
                string key = keys[index];
                if (!targetCapture.TryGetValue(key, out float current))
                {
                    error = "native resource bag contains an ambiguous mixed or buff key";
                    return false;
                }

                float replacement;
                if (TryGetMixedStatIndex(key, out int mixedIndex))
                {
                    if (!MixedCharacterStatComposition.TryCompose(
                            campaign.GetValue(mixedIndex),
                            residuals.GetValue(mixedIndex),
                            newCapture.GetContribution(key),
                            out replacement))
                    {
                        error = "mixed atom '" +
                            StateOwnershipPolicy.BoundDiagnosticKey(key) +
                            "' cannot be composed exactly";
                        return false;
                    }
                }
                else
                {
                    oldCapture.contributions.TryGetValue(key, out float oldValue);
                    newCapture.contributions.TryGetValue(key, out float newValue);
                    double result = (double)current + ((double)newValue - oldValue);
                    if (!IsValidScalar(current) || double.IsNaN(result) ||
                        double.IsInfinity(result) || Math.Abs(result) > MaxBuffScalarMagnitude)
                    {
                        error = "buff atom '" +
                            StateOwnershipPolicy.BoundDiagnosticKey(key) +
                            "' would produce an invalid value";
                        return false;
                    }
                    replacement = (float)result;
                    if (!IsValidScalar(replacement))
                    {
                        error = "buff atom '" +
                            StateOwnershipPolicy.BoundDiagnosticKey(key) +
                            "' cannot be represented safely";
                        return false;
                    }
                }

                int destination = -1;
                for (int slot = 0; slot < replacementTypes.Count; slot++)
                {
                    if (!string.Equals(replacementTypes[slot], key, StringComparison.Ordinal))
                        continue;
                    if (destination >= 0)
                    {
                        error = "native resource bag contains a duplicate buff key";
                        return false;
                    }
                    destination = slot;
                }
                if (destination >= 0)
                    replacementValues[destination] = replacement;
                else if (replacement != 0f)
                {
                    replacementTypes.Add(key);
                    replacementValues.Add(replacement);
                }
            }

            // This is the last active check. After it returns, every predicate
            // below reads exact frozen references, fields and collections only.
            if (!canMutate())
            {
                error = "mixed personal effect install authority changed during preflight";
                return false;
            }
            if (!ReferenceEquals(save.buffs, oldBuffs) ||
                !ReferenceEquals(ItemParamsField?.GetValue(owner), target) ||
                (passiveCampaignSourcePin != null && !passiveCampaignSourcePin()) ||
                !campaign.IsStillCurrent(false) ||
                !oldCapture.IsStillCurrent(false) ||
                !newCapture.IsStillCurrent(false) ||
                !targetCapture.IsStillCurrent(target))
            {
                error = "mixed personal effect roots or definitions changed before publication";
                return false;
            }

            try
            {
                var targetTypes = GameResTypesField?.GetValue(target) as List<string>;
                var targetValues = GameResValuesField?.GetValue(target) as List<float>;
                if (!ReferenceEquals(targetTypes, targetCapture.sourceTypes) ||
                    !ReferenceEquals(targetValues, targetCapture.sourceValues))
                {
                    error = "native parameter vectors changed before publication";
                    return false;
                }
                targetTypes.Clear();
                targetTypes.AddRange(replacementTypes);
                targetValues.Clear();
                targetValues.AddRange(replacementValues);
                save.buffs = newBuffs;
                error = string.Empty;
                return true;
            }
            catch (Exception)
            {
                error = "native parameter vectors could not publish the prepared overlay";
                return false;
            }
        }

        /// <summary>
        /// Publishes a local runtime buff-set transition for a prepared actor.
        /// Ordinary buff atoms retain their exact current non-buff residual;
        /// the eight mixed atoms are reconstructed only when their audited
        /// campaign part and zero owner residual can be proven from the current
        /// complete perk/buff state. No GameRes mutator or native callback runs
        /// during the terminal proof or publication.
        /// </summary>
        internal static bool TryReplaceRuntimeBuffContributions(
            Item owner,
            GameSave save,
            GameRes target,
            List<PlayerBuff> oldBuffs,
            List<PlayerBuff> newBuffs,
            MixedCharacterLiveCustody custody,
            Func<bool> canMutate,
            Func<bool> passiveAuthority,
            out List<PlayerBuff> publishedBuffs,
            out string error)
        {
            publishedBuffs = null;
            error = "runtime personal buff replacement could not be prepared";
            if (owner == null || save == null || target == null ||
                oldBuffs == null || newBuffs == null || canMutate == null ||
                custody == null || passiveAuthority == null ||
                !ReferenceEquals(custody.Save, save) ||
                !ReferenceEquals(custody.Item, owner) ||
                !ReferenceEquals(custody.Parameters, target) ||
                !ReferenceEquals(custody.Buffs, oldBuffs) ||
                !ReferenceEquals(save.buffs, oldBuffs) ||
                !ReferenceEquals(ItemParamsField?.GetValue(owner), target))
                return false;

            if (!PerkBonusProjection.TryCaptureCompleteMembership(
                    save,
                    out PerkBonusProjection.CampaignPerkMembershipCapture perks,
                    out error) ||
                !custody.Campaign.MatchesPerkMembership(perks) ||
                !TryCaptureContributions(oldBuffs,
                    out PersonalBuffContributionCapture oldCapture, out error) ||
                !TryCaptureContributions(newBuffs,
                    out PersonalBuffContributionCapture newCapture, out error) ||
                !GameResSignature.TryCapture(target,
                    out GameResSignature targetCapture))
                return false;

            var replacementTypes = new List<string>(targetCapture.types);
            var replacementValues = new List<float>(targetCapture.values);
            float replacementHp = targetCapture.hp;
            float replacementProgress = targetCapture.progress;
            float replacementMoney = targetCapture.money;
            float replacementDurability = targetCapture.durability;

            var touched = new HashSet<string>(StringComparer.Ordinal);
            string[] oldKeys = oldCapture.CopyContributionKeys();
            string[] newKeys = newCapture.CopyContributionKeys();
            for (int index = 0; index < oldKeys.Length; index++) touched.Add(oldKeys[index]);
            for (int index = 0; index < newKeys.Length; index++) touched.Add(newKeys[index]);
            for (int index = 0; index < PersonalMixedStatResiduals.Count; index++)
                touched.Add(PersonalMixedStatResiduals.GetKey(index));
            var keys = new List<string>(touched);
            keys.Sort(StringComparer.Ordinal);

            for (int index = 0; index < keys.Count; index++)
            {
                string key = keys[index];
                if (!targetCapture.TryGetValue(key, out float current))
                {
                    error = "native player parameters contain an ambiguous buff atom";
                    return false;
                }

                float oldValue = oldCapture.GetContribution(key);
                float newValue = newCapture.GetContribution(key);
                float replacement;
                if (TryGetMixedStatIndex(key, out int mixedIndex))
                {
                    if (!MixedCharacterStatComposition.TryDecompose(
                            current, custody.Campaign.GetValue(mixedIndex),
                            oldValue, out float residual) ||
                        !MixedCharacterStatComposition.SameFloatBits(
                            residual, custody.OwnerResiduals.GetValue(mixedIndex)) ||
                        !MixedCharacterStatComposition.TryCompose(
                            custody.Campaign.GetValue(mixedIndex),
                            custody.OwnerResiduals.GetValue(mixedIndex),
                            newValue, out replacement))
                    {
                        error = "mixed atom '" + key +
                            "' does not match the exact campaign, owner residual and buff composition";
                        return false;
                    }
                }
                else
                {
                    double delta = (double)newValue - oldValue;
                    double next = (double)current + delta;
                    if (!IsValidScalar(current) || double.IsNaN(next) ||
                        double.IsInfinity(next) || Math.Abs(next) > MaxBuffScalarMagnitude)
                    {
                        error = "buff atom '" +
                            StateOwnershipPolicy.BoundDiagnosticKey(key) +
                            "' would produce an invalid value";
                        return false;
                    }
                    replacement = (float)next;
                    if (!IsValidScalar(replacement))
                    {
                        error = "buff atom '" +
                            StateOwnershipPolicy.BoundDiagnosticKey(key) +
                            "' cannot be represented safely";
                        return false;
                    }
                }

                if (!StageGameResValue(key, replacement,
                        replacementTypes, replacementValues,
                        ref replacementHp, ref replacementProgress,
                        ref replacementMoney, ref replacementDurability,
                        out error))
                    return false;
            }

            if (replacementTypes.Count > 4096 || replacementTypes.Count != replacementValues.Count)
            {
                error = "runtime buff replacement exceeds the native resource bound";
                return false;
            }

            // This is the last active check. After it returns, the exact actor,
            // list, definitions and native resource content are checked without
            // invoking Steam, native getters, or user callbacks.
            if (!canMutate())
            {
                error = "runtime buff mutation authority changed during preparation";
                return false;
            }
            if (!passiveAuthority() || !ReferenceEquals(save.buffs, oldBuffs) ||
                !ReferenceEquals(ItemParamsField?.GetValue(owner), target) ||
                !custody.IsStillCurrentPassive(allowWorldRootTransition: false) ||
                !perks.IsStillCurrent(false) ||
                !oldCapture.IsStillCurrent(false) ||
                !newCapture.IsStillCurrent(false) ||
                !targetCapture.IsStillCurrent(target))
            {
                error = "runtime buff roots, actor or definitions changed before publication";
                return false;
            }

            var targetTypes = GameResTypesField?.GetValue(target) as List<string>;
            var targetValues = GameResValuesField?.GetValue(target) as List<float>;
            if (targetTypes == null || targetValues == null ||
                !ReferenceEquals(targetTypes, targetCapture.sourceTypes) ||
                !ReferenceEquals(targetValues, targetCapture.sourceValues))
            {
                error = "native parameter vectors changed before publication";
                return false;
            }

            float oldHp = targetCapture.hp;
            float oldProgress = targetCapture.progress;
            float oldMoney = targetCapture.money;
            float oldDurability = targetCapture.durability;
            try
            {
                targetTypes.Clear();
                targetTypes.AddRange(replacementTypes);
                targetValues.Clear();
                targetValues.AddRange(replacementValues);
                GameResHealthField.SetValue(target, replacementHp);
                GameResProgressField.SetValue(target, replacementProgress);
                GameResMoneyField.SetValue(target, replacementMoney);
                GameResDurabilityField.SetValue(target, replacementDurability);
                save.buffs = newBuffs;
                if (!MixedCharacterLiveCustody.TryPublishBuffReplacement(
                        custody, newBuffs, custody.Campaign, passiveAuthority,
                        out _))
                {
                    targetTypes.Clear();
                    targetTypes.AddRange(targetCapture.types);
                    targetValues.Clear();
                    targetValues.AddRange(targetCapture.values);
                    GameResHealthField.SetValue(target, oldHp);
                    GameResProgressField.SetValue(target, oldProgress);
                    GameResMoneyField.SetValue(target, oldMoney);
                    GameResDurabilityField.SetValue(target, oldDurability);
                    save.buffs = oldBuffs;
                    error = "runtime buff custody changed before publication completed";
                    return false;
                }
                publishedBuffs = newBuffs;
                error = string.Empty;
                return true;
            }
            catch (Exception)
            {
                error = "runtime buff state could not publish its prepared replacement";
                return false;
            }
        }

        private static bool StageGameResValue(
            string key,
            float value,
            List<string> types,
            List<float> values,
            ref float hp,
            ref float progress,
            ref float money,
            ref float durability,
            out string error)
        {
            error = string.Empty;
            if (key == "hp") hp = value;
            else if (key == "progress") progress = value;
            else if (key == "money") money = value;
            else if (key == "durability") durability = value;
            else
            {
                int found = -1;
                for (int index = 0; index < types.Count; index++)
                {
                    if (!string.Equals(types[index], key, StringComparison.Ordinal))
                        continue;
                    if (found >= 0)
                    {
                        error = "native resource bag contains a duplicate buff atom";
                        return false;
                    }
                    found = index;
                }
                if (found >= 0)
                    values[found] = value;
                else if (value != 0f)
                {
                    types.Add(key);
                    values.Add(value);
                }
            }
            return true;
        }

        /// <summary>
        /// Applies only the catalogued campaign-capacity minimum. body_max also
        /// contains the buff_skull overlay, so synchronizing its raw value would
        /// overwrite personal state. Validate the full local buff set first and
        /// leave every other mixed scalar and contribution untouched.
        /// </summary>
        internal static bool TryEnsureCampaignBodyCapacityMinimum(
            GameRes target,
            IList<PlayerBuff> buffs,
            float minimum,
            string producerSource,
            Func<bool> canMutate,
            out bool changed,
            out string error)
        {
            changed = false;
            // Fail closed: the body-capacity write needs its current-session check.
            if (!IsMutationCurrent(canMutate))
            {
                error = "campaign body-capacity write is not current";
                return false;
            }
            if (target == null || !CampaignBodyCapacityComponent.IsValidValue(minimum) ||
                StateOwnershipPolicy.ClassifyPlayerGameResParameter("body_max")
                    .Ownership != StateOwnershipKind.ContextualSplit)
            {
                error = "campaign body-capacity projection is unavailable";
                return false;
            }

            if (!TryAggregateContributions(
                    buffs,
                    out Dictionary<string, float> contributions,
                    out error))
                return false;

            contributions.TryGetValue("body_max", out float personalOverlay);
            LivePersonalMutationResolution resolution =
                LivePersonalMutationAuthority.TryCreateForGameRes(
                    target,
                    out LivePersonalMutationAuthority authority,
                    out error);
            if (resolution == LivePersonalMutationResolution.OfflineOrPreSpawn)
            {
                float current = target.Get("body_max", 0f);
                if (!CampaignBodyCapacity.TryApplyMinimum(
                        current, personalOverlay, minimum, out float repaired))
                {
                    error = "campaign body-capacity minimum has invalid mixed values";
                    return false;
                }

                if (MixedCharacterStatComposition.SameFloatBits(repaired, current))
                {
                    error = string.Empty;
                    return true;
                }

                target.Set("body_max", repaired);
                changed = !MixedCharacterStatComposition.SameFloatBits(
                    target.Get("body_max", 0f), current);
                if (!MixedCharacterStatComposition.SameFloatBits(
                        target.Get("body_max", 0f), repaired))
                {
                    error = "campaign body-capacity setter did not publish its requested value";
                    changed = false;
                    return false;
                }
                error = string.Empty;
                return true;
            }
            if (resolution != LivePersonalMutationResolution.Authorized ||
                authority == null || !ReferenceEquals(authority.Parameters, target) ||
                !ReferenceEquals(authority.Save?.buffs, buffs) ||
                !authority.ValidateActive())
            {
                error = "campaign body-capacity repair lacks the exact live owner authority";
                return false;
            }
            if (!CampaignBodyCapacityProducerPolicy.IsApprovedQuestMinimum(
                    producerSource, minimum))
            {
                error = "live body-capacity minimum is outside the exact story-catalog source";
                return false;
            }
            GameSave liveSave = authority.Save;
            if (!MixedCharacterLiveCustody.TryGetCurrent(
                    authority, out MixedCharacterLiveCustody custody, out error) ||
                !PerkBonusProjection.TryCaptureCompleteMembership(
                    liveSave,
                    out PerkBonusProjection.CampaignPerkMembershipCapture livePerks,
                    out error) ||
                !TryCaptureContributions(buffs,
                    out PersonalBuffContributionCapture liveBuffs, out error) ||
                !GameResSignature.TryCapture(target,
                    out GameResSignature currentCapture) ||
                !custody.Campaign.MatchesPerkMembership(livePerks) ||
                !ReferenceEquals(custody.Buffs, buffs) ||
                !currentCapture.TryGetValue("body_max", out float rawCurrent))
            {
                if (string.IsNullOrEmpty(error))
                    error = "live body-capacity source or owner composition is unavailable";
                return false;
            }

            float campaignCurrent = custody.BodyCapacity?.Value ?? -1f;
            float ownerResidual = custody.OwnerResiduals.GetValue(3);
            float buffOverlay = liveBuffs.GetContribution("body_max");
            if (!CampaignBodyCapacityComponent.IsValidValue(campaignCurrent) ||
                !MixedCharacterStatComposition.TryCompose(
                    campaignCurrent, ownerResidual, buffOverlay,
                    out float expectedCurrent) ||
                !MixedCharacterStatComposition.SameFloatBits(
                    rawCurrent, expectedCurrent))
            {
                error = "live body-capacity scalar does not match its exact owner/campaign composition";
                return false;
            }

            float campaignNext = Math.Max(campaignCurrent, minimum);
            if (!CampaignBodyCapacityComponent.IsValidValue(campaignNext))
            {
                error = "story-catalog body-capacity minimum is outside its supported range";
                return false;
            }
            if (MixedCharacterStatComposition.SameFloatBits(
                    campaignCurrent, campaignNext))
            {
                if (!livePerks.IsStillCurrent(false) ||
                    !liveBuffs.IsStillCurrent(true) || !authority.ValidateActive() ||
                    !authority.IsStillCurrentPassive() ||
                    !custody.IsStillCurrentPassive(allowWorldRootTransition: false) ||
                    !currentCapture.IsStillCurrent(target))
                {
                    error = "live body-capacity minimum source changed before its no-op readback";
                    return false;
                }
                error = string.Empty;
                return true;
            }

            if (!MixedCharacterStatComposition.TryCompose(
                    campaignNext, ownerResidual, buffOverlay,
                    out float rawNext) ||
                !livePerks.IsStillCurrent(false) ||
                !liveBuffs.IsStillCurrent(true) || !authority.ValidateActive())
            {
                error = "live body-capacity minimum could not be prepared";
                return false;
            }
            if (!authority.IsStillCurrentPassive() ||
                !custody.IsStillCurrentPassive(allowWorldRootTransition: false) ||
                !ReferenceEquals(liveSave.buffs, buffs) ||
                !livePerks.IsStillCurrent(false) || !liveBuffs.IsStillCurrent(false) ||
                !currentCapture.IsStillCurrent(target))
            {
                error = "live body-capacity roots changed before publication";
                return false;
            }

            if (!TryPublishPreparedBodyCapacityValue(
                    target, currentCapture, rawCurrent, rawNext, out error))
                return false;
            var updatedBody = new CampaignBodyCapacityComponent(
                campaignNext, custody.BodyCapacity.Source);
            if (!CampaignMixedStatValues.TryCreate(livePerks, updatedBody,
                    out CampaignMixedStatValues updatedCampaign, out error) ||
                !authority.IsStillCurrentPassive() ||
                !ReferenceEquals(liveSave.buffs, buffs) ||
                !liveBuffs.IsStillCurrent(false) ||
                !TryReadSingleResourceValue(target, "body_max", out float readback) ||
                !MixedCharacterStatComposition.SameFloatBits(readback, rawNext))
            {
                RestoreGameResSignature(target, currentCapture);
                error = "live body-capacity minimum did not retain its exact readback";
                return false;
            }
            if (!MixedCharacterLiveCustody.TryPublishCampaignReplacement(
                    custody, updatedCampaign, authority.IsStillCurrentPassive,
                    out _))
            {
                RestoreGameResSignature(target, currentCapture);
                error = "live campaign body-capacity custody changed before publication completed";
                return false;
            }
            changed = true;
            error = string.Empty;
            return true;
        }

        /// <summary>
        /// Applies one audited connected npc_inquisitor body_max +1 to the exact
        /// owner's campaign body capacity. The binding is mandatory: the caller
        /// captures it from the accepted session before any callback-capable read
        /// (<see cref="MixedStatOperationBindings.TryCapture"/>), and this method
        /// rechecks it where it already runs its active readers and inside every
        /// callback-free pin up to the custody publication. A typed session whose
        /// head advanced, whose session or actor was replaced, or whose target was
        /// swapped during a callback refuses before the native write; an untyped
        /// binding keeps the original route.
        /// </summary>
        internal static bool TryApplyInquisitorBodyCapacityIncrement(
            LivePersonalMutationAuthority authority,
            string scriptName,
            string graphName,
            string parameterName,
            float amount,
            float nodePositionX,
            float nodePositionY,
            Func<bool> passiveProducerPin,
            MixedStatOperationBinding binding,
            out MixedCharacterLiveCustody publishedCustody,
            out bool changed,
            out string error)
        {
            publishedCustody = null;
            changed = false;
            error = "native campaign body-capacity increment is not an approved producer";
            if (authority == null || passiveProducerPin == null ||
                !CampaignBodyCapacityProducerPolicy.IsApprovedInquisitorIncrement(
                    scriptName, graphName, parameterName, amount,
                    nodePositionX, nodePositionY) ||
                !ReferenceEquals(authority.Parameters,
                    authority.Player?.data?.GetParams()))
                return false;
            if (binding == null || !binding.Covers(
                    MixedStatOperationKind.InquisitorBodyIncrement,
                    authority.Handle?.SteamId ?? 0UL, authority.Parameters))
            {
                error = "the Inquisitor increment has no campaign operation binding for this owner and target";
                return false;
            }
            Func<bool> boundProducerPin = () => passiveProducerPin() &&
                binding.IsPassiveCurrent();

            GameRes target = authority.Parameters;
            GameSave save = authority.Save;
            List<PlayerBuff> buffs = save?.buffs;
            if (target == null || buffs == null ||
                !MixedCharacterLiveCustody.TryGetCurrent(
                    authority, out MixedCharacterLiveCustody custody, out error) ||
                !TryCaptureContributions(buffs,
                    out PersonalBuffContributionCapture buffCapture,
                    out error) ||
                !PerkBonusProjection.TryCaptureCompleteMembership(
                    save, out PerkBonusProjection.CampaignPerkMembershipCapture perks,
                    out error) ||
                !GameResSignature.TryCapture(target,
                    out GameResSignature targetCapture) ||
                !custody.Campaign.MatchesPerkMembership(perks) ||
                !ReferenceEquals(custody.Buffs, buffs))
                return false;

            if (!targetCapture.TryGetValue("body_max", out float current))
            {
                error = "native player parameters contain an ambiguous body-capacity atom";
                return false;
            }
            float currentCampaign = custody.BodyCapacity?.Value ?? -1f;
            float nextCampaign = currentCampaign + amount;
            float overlay = buffCapture.GetContribution("body_max");
            float ownerResidual = custody.OwnerResiduals.GetValue(3);
            if (!IsValidScalar(current) ||
                !CampaignBodyCapacityComponent.IsValidValue(currentCampaign) ||
                !CampaignBodyCapacityComponent.IsValidValue(nextCampaign) ||
                !MixedCharacterStatComposition.TryCompose(
                    currentCampaign, ownerResidual, overlay, out float expectedCurrent) ||
                !MixedCharacterStatComposition.SameFloatBits(current, expectedCurrent) ||
                !MixedCharacterStatComposition.TryCompose(
                    nextCampaign, ownerResidual, overlay, out float next))
            {
                error = "native body-capacity increment does not match the exact owner/campaign composition";
                return false;
            }
            if (MixedCharacterStatComposition.SameFloatBits(currentCampaign, nextCampaign))
            {
                string noOpBindingError = string.Empty;
                if (!buffCapture.IsStillCurrent(true) ||
                    !authority.ValidateActive() ||
                    !binding.TryRecheckActive(out noOpBindingError) ||
                    !authority.IsStillCurrentPassive() ||
                    !boundProducerPin() ||
                    !buffCapture.IsStillCurrent(false) ||
                    !targetCapture.IsStillCurrent(target) ||
                    !custody.IsStillCurrentPassive(allowWorldRootTransition: false))
                {
                    error = string.IsNullOrEmpty(noOpBindingError)
                        ? "native body-capacity producer changed before its no-op readback"
                        : noOpBindingError;
                    return false;
                }
                error = string.Empty;
                return true;
            }

            if (!buffCapture.IsStillCurrent(true) || !authority.ValidateActive())
            {
                error = "native buff definitions or actor changed during body-capacity preparation";
                return false;
            }
            // The head read crosses storage callbacks, so it runs with the other
            // active readers and is followed by the callback-free terminal pin.
            if (!binding.TryRecheckActive(out string bindingError))
            {
                error = bindingError;
                return false;
            }
            if (!authority.IsStillCurrentPassive() ||
                !ReferenceEquals(save.buffs, buffs) ||
                !buffCapture.IsStillCurrent(false) ||
                !targetCapture.IsStillCurrent(target) ||
                !custody.IsStillCurrentPassive(allowWorldRootTransition: false) ||
                !boundProducerPin())
            {
                error = "native body-capacity producer roots changed before publication";
                return false;
            }

            if (!TryPublishPreparedBodyCapacityValue(
                    target, targetCapture, current, next, out error))
                return false;
            var bodyCapacity = new CampaignBodyCapacityComponent(
                nextCampaign, custody.BodyCapacity.Source);
            if (!CampaignMixedStatValues.TryCreate(perks, bodyCapacity,
                    out CampaignMixedStatValues updatedCampaign, out error) ||
                !authority.IsStillCurrentPassive() ||
                !ReferenceEquals(save.buffs, buffs) ||
                !buffCapture.IsStillCurrent(false) || !boundProducerPin() ||
                !TryReadSingleResourceValue(target, "body_max", out float readback) ||
                !MixedCharacterStatComposition.SameFloatBits(readback, next))
            {
                error = "native body-capacity producer did not retain its exact readback";
                RestoreGameResSignature(target, targetCapture);
                return false;
            }
            if (!MixedCharacterLiveCustody.TryPublishCampaignReplacement(
                    custody, updatedCampaign, boundProducerPin,
                    out publishedCustody))
            {
                RestoreGameResSignature(target, targetCapture);
                error = "native body-capacity custody changed before publication completed";
                publishedCustody = null;
                return false;
            }
            changed = !MixedCharacterStatComposition.SameFloatBits(
                currentCampaign, nextCampaign);
            error = string.Empty;
            return true;
        }

        /// <summary>
        /// Installs an authenticated host Cbody projection on this machine's
        /// admitted owner while retaining that owner's exact residual and
        /// current buff overlay. The value itself is never primitive-write
        /// authority; the caller must already hold the live owner authority.
        /// </summary>
        /// <remarks>
        /// The binding is mandatory and is captured by the caller from the accepted
        /// session before any callback-capable read. It is rechecked with the other
        /// active readers, inside every callback-free pin up to the custody
        /// publication, and after the native write. A typed session whose head
        /// advanced, whose session or actor was replaced, or whose target was
        /// swapped during a callback refuses before the native write.
        /// </remarks>
        internal static bool TryInstallCampaignBodyCapacityProjection(
            LivePersonalMutationAuthority authority,
            MixedCharacterLiveCustody expectedCustody,
            float campaignBodyCapacity,
            Func<bool> passiveProjectionPin,
            MixedStatOperationBinding binding,
            out MixedCharacterLiveCustody installedCustody,
            out bool changed,
            out string error)
        {
            installedCustody = null;
            changed = false;
            error = "typed campaign body-capacity projection is unavailable";
            if (authority == null || expectedCustody == null ||
                passiveProjectionPin == null ||
                !CampaignBodyCapacityComponent.IsValidValue(campaignBodyCapacity) ||
                !ReferenceEquals(authority.Parameters,
                    authority.Player?.data?.GetParams()) ||
                !authority.ValidateActive() ||
                !MixedCharacterLiveCustody.TryGetCurrent(
                    authority, out MixedCharacterLiveCustody currentCustody,
                    out error) || !ReferenceEquals(currentCustody, expectedCustody))
                return false;
            if (binding == null || !binding.Covers(
                    MixedStatOperationKind.CampaignBodyProjection,
                    authority.Handle?.SteamId ?? 0UL, authority.Parameters))
            {
                error = "the campaign body-capacity projection has no campaign operation binding for this owner and target";
                return false;
            }
            Func<bool> boundProjectionPin = () => passiveProjectionPin() &&
                binding.IsPassiveCurrent();

            GameRes target = authority.Parameters;
            GameSave save = authority.Save;
            List<PlayerBuff> liveBuffs = save?.buffs;
            if (target == null || liveBuffs == null ||
                !TryCaptureContributions(liveBuffs,
                    out PersonalBuffContributionCapture buffCapture, out error) ||
                !PerkBonusProjection.TryCaptureCompleteMembership(save,
                    out PerkBonusProjection.CampaignPerkMembershipCapture perks,
                    out error) ||
                !GameResSignature.TryCapture(target,
                    out GameResSignature source) ||
                !expectedCustody.Campaign.MatchesPerkMembership(perks) ||
                !ReferenceEquals(expectedCustody.Buffs, liveBuffs) ||
                !source.TryGetValue("body_max", out float currentRaw))
                return false;

            float currentCampaign = expectedCustody.BodyCapacity?.Value ?? -1f;
            float ownerResidual = expectedCustody.OwnerResiduals.GetValue(3);
            float overlay = buffCapture.GetContribution("body_max");
            if (!CampaignBodyCapacityComponent.IsValidValue(currentCampaign) ||
                !MixedCharacterStatComposition.TryCompose(
                    currentCampaign, ownerResidual, overlay,
                    out float expectedRaw) ||
                !MixedCharacterStatComposition.SameFloatBits(
                    currentRaw, expectedRaw) ||
                !MixedCharacterStatComposition.TryCompose(
                    campaignBodyCapacity, ownerResidual, overlay,
                    out float nextRaw))
            {
                error = "typed body capacity does not match the exact local C/R/buff composition";
                return false;
            }

            string projectionBindingError = string.Empty;
            if (!buffCapture.IsStillCurrent(true) || !authority.ValidateActive() ||
                !binding.TryRecheckActive(out projectionBindingError) ||
                !authority.IsStillCurrentPassive() ||
                !expectedCustody.IsStillCurrentPassive(allowWorldRootTransition: false) ||
                !boundProjectionPin() || !buffCapture.IsStillCurrent(false) ||
                !source.IsStillCurrent(target) || !ReferenceEquals(save.buffs, liveBuffs))
            {
                error = string.IsNullOrEmpty(projectionBindingError)
                    ? "typed body-capacity source changed before native publication"
                    : projectionBindingError;
                return false;
            }

            if (!MixedCharacterStatComposition.SameFloatBits(
                    currentCampaign, campaignBodyCapacity))
            {
                if (!TryPublishPreparedBodyCapacityValue(
                        target, source, currentRaw, nextRaw, out error))
                    return false;
            }

            CampaignBodyCapacityComponent updatedBody;
            CampaignMixedStatValues updatedCampaign;
            if (!CampaignBodyCapacityComponent.IsValidValue(campaignBodyCapacity))
                return false;
            try
            {
                updatedBody = new CampaignBodyCapacityComponent(
                    campaignBodyCapacity, expectedCustody.BodyCapacity.Source);
            }
            catch (ArgumentException)
            {
                RestoreGameResSignature(target, source);
                error = "typed campaign body capacity lost its exact source binding";
                return false;
            }
            if (!CampaignMixedStatValues.TryCreate(perks, updatedBody,
                    out updatedCampaign, out error) ||
                !authority.IsStillCurrentPassive() ||
                !expectedCustody.IsStillCurrentPassive(
                    allowWorldRootTransition: false, allowCampaignReplacement: true) ||
                !ReferenceEquals(save.buffs, liveBuffs) ||
                !buffCapture.IsStillCurrent(false) || !boundProjectionPin() ||
                !TryReadSingleResourceValue(target, "body_max", out float readback) ||
                !MixedCharacterStatComposition.SameFloatBits(readback, nextRaw))
            {
                if (!MixedCharacterStatComposition.SameFloatBits(
                        currentCampaign, campaignBodyCapacity))
                    RestoreGameResSignature(target, source);
                error = "typed body-capacity projection failed exact readback or owner pin";
                return false;
            }

            if (!MixedCharacterLiveCustody.TryPublishCampaignReplacement(
                    expectedCustody, updatedCampaign, boundProjectionPin,
                    out installedCustody))
            {
                if (!MixedCharacterStatComposition.SameFloatBits(
                        currentCampaign, campaignBodyCapacity))
                    RestoreGameResSignature(target, source);
                error = "typed body-capacity custody changed before publication completed";
                installedCustody = null;
                return false;
            }

            changed = !MixedCharacterStatComposition.SameFloatBits(
                currentCampaign, campaignBodyCapacity);
            error = string.Empty;
            return true;
        }

        private static void RestoreGameResSignature(
            GameRes target, GameResSignature capture)
        {
            try
            {
                if (target == null || capture == null ||
                    !ReferenceEquals(GameResTypesField?.GetValue(target),
                        capture.sourceTypes) ||
                    !ReferenceEquals(GameResValuesField?.GetValue(target),
                        capture.sourceValues))
                    return;
                capture.sourceTypes.Clear();
                capture.sourceTypes.AddRange(capture.types);
                capture.sourceValues.Clear();
                capture.sourceValues.AddRange(capture.values);
                GameResHealthField.SetValue(target, capture.hp);
                GameResProgressField.SetValue(target, capture.progress);
                GameResMoneyField.SetValue(target, capture.money);
                GameResDurabilityField.SetValue(target, capture.durability);
            }
            catch (Exception)
            {
                // Rollback is callback-free and bounded. A broken reflected
                // layout already fails the exact source boundary above.
            }
        }

        private static bool TryPublishPreparedBodyCapacityValue(
            GameRes target,
            GameResSignature capture,
            float expectedCurrent,
            float nextValue,
            out string error)
        {
            error = "prepared body-capacity value could not be published";
            if (target == null || capture == null || !IsValidScalar(nextValue) ||
                !capture.TryGetValue("body_max", out float current) ||
                !MixedCharacterStatComposition.SameFloatBits(current, expectedCurrent))
                return false;

            var replacementTypes = new List<string>(capture.types);
            var replacementValues = new List<float>(capture.values);
            int destination = -1;
            for (int index = 0; index < replacementTypes.Count; index++)
            {
                if (!string.Equals(replacementTypes[index], "body_max",
                        StringComparison.Ordinal))
                    continue;
                if (destination >= 0)
                {
                    error = "native player parameters contain a duplicate body-capacity atom";
                    return false;
                }
                destination = index;
            }
            if (destination >= 0)
                replacementValues[destination] = nextValue;
            else if (nextValue != 0f)
            {
                replacementTypes.Add("body_max");
                replacementValues.Add(nextValue);
            }

            var targetTypes = GameResTypesField?.GetValue(target) as List<string>;
            var targetValues = GameResValuesField?.GetValue(target) as List<float>;
            if (!ReferenceEquals(targetTypes, capture.sourceTypes) ||
                !ReferenceEquals(targetValues, capture.sourceValues) ||
                !capture.IsStillCurrent(target))
            {
                error = "native player parameter vectors changed before body-capacity publication";
                return false;
            }

            try
            {
                targetTypes.Clear();
                targetTypes.AddRange(replacementTypes);
                targetValues.Clear();
                targetValues.AddRange(replacementValues);
            }
            catch (Exception)
            {
                error = "native body-capacity vectors could not publish the prepared value";
                return false;
            }
            error = string.Empty;
            return true;
        }

        private static bool TryReadSingleResourceValue(
            GameRes target, string key, out float value)
        {
            value = 0f;
            if (target == null || string.IsNullOrEmpty(key))
                return false;
            var types = GameResTypesField?.GetValue(target) as List<string>;
            var values = GameResValuesField?.GetValue(target) as List<float>;
            if (types == null || values == null || types.Count != values.Count)
                return false;
            int found = -1;
            for (int index = 0; index < types.Count; index++)
            {
                if (!string.Equals(types[index], key, StringComparison.Ordinal))
                    continue;
                if (found >= 0)
                    return false;
                found = index;
            }
            if (found >= 0)
                value = values[found];
            return found >= 0 || value == 0f;
        }

        private static bool TryAggregateContributions(
            IList<PlayerBuff> buffs,
            out Dictionary<string, float> contributions,
            out string error)
        {
            contributions = new Dictionary<string, float>(StringComparer.Ordinal);
            if (!PersonalBuffFieldBoundary.EnsureCoverage(typeof(PlayerBuff)))
            {
                error = "native buff record contains unclassified fields";
                return false;
            }
            if (buffs == null)
            {
                error = string.Empty;
                return true;
            }
            if (buffs.Count == 0)
            {
                error = string.Empty;
                return true;
            }
            if (buffs.Count > MaxBuffCount)
            {
                error = "active buff count exceeds its bound";
                return false;
            }
            if (GameBalance.me == null)
            {
                error = "buff definitions are unavailable";
                return false;
            }

            var buffIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < buffs.Count; i++)
            {
                PlayerBuff buff = buffs[i];
                string buffId = buff?.buff_id;
                string normalizedId = string.IsNullOrWhiteSpace(buffId)
                    ? string.Empty
                    : buffId.Trim();
                if (buff == null || !PersonalBuffFieldBoundary.EnsureCoverage(buff.GetType()) ||
                    string.IsNullOrEmpty(normalizedId) ||
                    normalizedId.Length >
                        StateOwnershipPolicy.MaxReplicatedKeyLength ||
                    !string.Equals(buffId, normalizedId, StringComparison.Ordinal) ||
                    !IsValidBuffTimestamp(buff.end_time) ||
                    !TryReadTickTime(buff, out float tickTime) ||
                    !IsFinite(tickTime) || tickTime < 0f ||
                    tickTime > MaxBuffTickPeriod)
                {
                    error = "active buff record at index " + i + " is invalid";
                    return false;
                }
                if (!buffIds.Add(normalizedId))
                {
                    error = "active buff '" +
                            StateOwnershipPolicy.BoundDiagnosticKey(normalizedId) +
                            "' is duplicated";
                    return false;
                }

                BuffDefinition definition;
                try
                {
                    definition =
                        GameBalance.me.GetData<BuffDefinition>(normalizedId);
                }
                catch (Exception)
                {
                    definition = null;
                }
                if (definition == null || definition.res == null ||
                    string.IsNullOrEmpty(definition.id) ||
                    !string.Equals(
                        definition.id,
                        normalizedId,
                        StringComparison.Ordinal) ||
                    !IsFinite(definition.tick_period) ||
                    definition.tick_period < 0f ||
                    definition.tick_period > MaxBuffTickPeriod)
                {
                    error = "definition for active buff '" +
                            StateOwnershipPolicy.BoundDiagnosticKey(normalizedId) +
                            "' is missing or inconsistent";
                    return false;
                }

                if (!TryValidateDefinitionScripts(
                        definition,
                        normalizedId,
                        out error))
                {
                    return false;
                }

                List<GameResAtom> atoms;
                try
                {
                    atoms = definition.res.ToAtomList(1f);
                }
                catch (Exception)
                {
                    atoms = null;
                }
                if (atoms == null || atoms.Count > MaxAtomsPerDefinition)
                {
                    error = "resource atoms for active buff '" +
                            StateOwnershipPolicy.BoundDiagnosticKey(normalizedId) +
                            "' are unavailable or exceed their bound";
                    return false;
                }

                var definitionKeys =
                    new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (int j = 0; j < atoms.Count; j++)
                {
                    GameResAtom atom = atoms[j];
                    string key = atom?.type;
                    string normalizedKey = StateOwnershipPolicy
                        .CanonicalizeBuffDefinitionResourceAtomKey(key);
                    StateOwnershipRule rule = StateOwnershipPolicy
                        .ClassifyBuffDefinitionResourceAtom(normalizedKey);
                    if (atom == null || string.IsNullOrEmpty(normalizedKey) ||
                        normalizedKey.Length >
                            StateOwnershipPolicy.MaxReplicatedKeyLength ||
                        !string.Equals(
                            key,
                            normalizedKey,
                            StringComparison.Ordinal) ||
                        rule.Ownership != StateOwnershipKind.Derived ||
                        !definitionKeys.Add(normalizedKey) ||
                        !IsValidScalar(atom.value))
                    {
                        error = "resource atom '" +
                                StateOwnershipPolicy.BoundDiagnosticKey(key) +
                                "' on active buff '" +
                                StateOwnershipPolicy.BoundDiagnosticKey(normalizedId) +
                                "' is invalid or unclassified";
                        return false;
                    }

                    contributions.TryGetValue(
                        normalizedKey,
                        out float accumulated);
                    double sum = (double)accumulated + atom.value;
                    if (double.IsNaN(sum) || double.IsInfinity(sum) ||
                        Math.Abs(sum) > MaxBuffScalarMagnitude)
                    {
                        error = "aggregate buff atom '" +
                                StateOwnershipPolicy.BoundDiagnosticKey(
                                    normalizedKey) +
                                "' exceeds its supported range";
                        return false;
                    }
                    contributions[normalizedKey] = (float)sum;
                }
            }

            error = string.Empty;
            return true;
        }

        /// <summary>
        /// Tick phase is session-derived. A restored character starts a fresh
        /// period instead of trusting persisted timing backlog from another
        /// runtime session.
        /// </summary>
        public static bool TryResetTickTime(PlayerBuff buff)
        {
            if (buff == null || PlayerBuffTickTimeField == null ||
                PlayerBuffTickTimeField.FieldType != typeof(float))
            {
                return false;
            }

            try
            {
                PlayerBuffTickTimeField.SetValue(buff, 0f);
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool TryValidateDefinitionScripts(
            BuffDefinition definition,
            string buffId,
            out string error)
        {
            if (!TryReadRawExpression(definition.se_start, out string start) ||
                !TryReadRawExpression(definition.se_finish, out string finish) ||
                !TryReadRawExpression(definition.se_tick, out string tick))
            {
                error = "scripts for active buff '" +
                        StateOwnershipPolicy.BoundDiagnosticKey(buffId) +
                        "' are unavailable or exceed their bound";
                return false;
            }
            if (!string.IsNullOrEmpty(start) ||
                !string.IsNullOrEmpty(finish))
            {
                error = "active buff '" +
                        StateOwnershipPolicy.BoundDiagnosticKey(buffId) +
                        "' has an unaudited start or finish script";
                return false;
            }

            bool hasApprovedTick = StateOwnershipPolicy
                .TryGetApprovedBuffTickExpression(
                    buffId,
                    out string approvedTick);
            if ((hasApprovedTick && !string.Equals(
                     tick,
                     approvedTick,
                     StringComparison.Ordinal)) ||
                (!hasApprovedTick && !string.IsNullOrEmpty(tick)))
            {
                error = "active buff '" +
                        StateOwnershipPolicy.BoundDiagnosticKey(buffId) +
                        "' has an unaudited tick script";
                return false;
            }
            // PlayerBuff.CustomUpdate subtracts only one period after a frame
            // hitch, so a legitimate live phase may temporarily exceed the
            // period. The record-level finite/nonnegative/global bound above is
            // the safe persisted invariant; retained phases are reset on restore.
            if (hasApprovedTick && definition.tick_period <= 0f)
            {
                error = "active buff '" +
                        StateOwnershipPolicy.BoundDiagnosticKey(buffId) +
                        "' has an invalid tick period";
                return false;
            }

            error = string.Empty;
            return true;
        }

        private static bool TryReadRawExpression(
            SmartExpression expression,
            out string raw)
        {
            raw = string.Empty;
            if (expression == null)
                return false;

            try
            {
                raw = expression.GetRawExpressionString() ?? string.Empty;
                return raw.Length <= MaxBuffExpressionLength;
            }
            catch (Exception)
            {
                raw = string.Empty;
                return false;
            }
        }

        private static bool IsValidScalar(float value)
        {
            return IsFinite(value) &&
                   Math.Abs((double)value) <= MaxBuffScalarMagnitude;
        }

        internal static bool TryReadTickTime(
            PlayerBuff buff,
            out float tickTime)
        {
            tickTime = 0f;
            if (buff == null || PlayerBuffTickTimeField == null ||
                PlayerBuffTickTimeField.FieldType != typeof(float))
            {
                return false;
            }

            try
            {
                object value = PlayerBuffTickTimeField.GetValue(buff);
                if (!(value is float parsed))
                    return false;
                tickTime = parsed;
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        internal static bool TryWriteTickTime(PlayerBuff buff, float tickTime)
        {
            if (buff == null || PlayerBuffTickTimeField == null ||
                PlayerBuffTickTimeField.FieldType != typeof(float) ||
                !IsFinite(tickTime) || tickTime < 0f ||
                tickTime > MaxBuffTimeMagnitude)
                return false;
            try
            {
                PlayerBuffTickTimeField.SetValue(buff, tickTime);
                return TryReadTickTime(buff, out float observed) &&
                    SameFloatBits(observed, tickTime);
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool IsFinite(float value)
        {
            return !float.IsNaN(value) && !float.IsInfinity(value);
        }

        private static bool TryGetMixedStatIndex(string key, out int index)
        {
            for (int candidate = 0; candidate < PersonalMixedStatResiduals.Count; candidate++)
            {
                if (string.Equals(key, PersonalMixedStatResiduals.GetKey(candidate),
                        StringComparison.Ordinal))
                {
                    index = candidate;
                    return true;
                }
            }
            index = -1;
            return false;
        }

        private static GameBalance ReadBalanceInstance()
        {
            try
            {
                return BalanceInstanceField != null &&
                       BalanceInstanceField.IsStatic &&
                       BalanceInstanceField.FieldType == typeof(GameBalance)
                    ? BalanceInstanceField.GetValue(null) as GameBalance
                    : null;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static float ReadFloat(FieldInfo field, object target)
        {
            if (field == null || target == null ||
                field.FieldType != typeof(float))
                throw new InvalidOperationException(
                    "native GameRes scalar field is unavailable");
            object value = field.GetValue(target);
            if (!(value is float parsed))
                throw new InvalidOperationException(
                    "native GameRes scalar field has an unexpected value");
            return parsed;
        }

        private static bool SameFloatBits(float left, float right)
        {
            return new FloatBits { Value = left }.Bits ==
                   new FloatBits { Value = right }.Bits;
        }

        [StructLayout(LayoutKind.Explicit)]
        private struct FloatBits
        {
            [FieldOffset(0)] public float Value;
            [FieldOffset(0)] public int Bits;
        }
    }
}
