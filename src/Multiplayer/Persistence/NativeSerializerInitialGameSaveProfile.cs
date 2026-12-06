using System;
using System.Collections.Generic;
using System.Reflection;
using System.Security.Cryptography;
using System.Threading;
using UnityEngine;
using GraveyardKeeperCoop.Multiplayer;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// Immutable evidence that the fixed initial-only GameSave root was
    /// serialized, scanned, and round-tripped by the current native serializer.
    /// This is not a general ingress profile or installation permit.
    /// </summary>
    internal sealed class NativeSerializerInitialGameSaveProfile
    {
        private readonly byte[] headerToken;
        private readonly NativeSaveBinaryPreflight.TextLayout tableLayout;
        private readonly NativeSaveBinaryPreflight.TextLayout rawLayout;
        private readonly bool tableXor;
        private readonly bool rawXor;
        private readonly NativeSaveBinaryPreflight.CharacterLayout characterLayout;
        private readonly bool characterXor;
        private readonly NativeSaveBinaryPreflight.EnumEncoding enumEncoding;
        private readonly NativeSaveBinaryPreflight.TypeShape root;
        private readonly Assembly gameAssembly;
        private readonly Type serializerType;
        private readonly MethodInfo serializeMethod;
        private readonly MethodInfo deserializeMethod;
        private readonly NativeBootstrapH1PrivateSerializerProbe.ProbeReceipt
            h1ProbeReceipt;
        private readonly NativeBootstrapH1SerializerClosureReceipt h1SerializerClosure;
        private readonly NativeSaveBinaryPreflight.Profile h1ScannerProfile;
        private readonly GameSave h1Fixture;
        private readonly string h1ProbeFrameSha256;
        private readonly int h1ProbeFrameLength;

        private NativeSerializerInitialGameSaveProfile(
            NativeSaveBinaryPreflight.Profile profile, Assembly assembly,
            Type exactSerializerType, MethodInfo serialize, MethodInfo deserialize,
            NativeBootstrapH1PrivateSerializerProbe.ProbeReceipt privateProbeReceipt = null,
            NativeBootstrapH1SerializerClosureReceipt privateProbeClosure = null,
            NativeSaveBinaryPreflight.Profile scannerProfileIdentity = null,
            GameSave privateFixture = null, string privateProbeFrameSha256 = null,
            int privateProbeFrameLength = 0)
        {
            headerToken = (byte[])profile.HeaderToken.Clone();
            tableLayout = profile.Strings.TableLayout;
            rawLayout = profile.Strings.RawLayout;
            tableXor = profile.Strings.TableXorLowCharacters;
            rawXor = profile.Strings.RawXorLowCharacters;
            characterLayout = profile.Strings.CharacterLayout;
            characterXor = profile.Strings.XorCharacter;
            enumEncoding = profile.Enums;
            root = CloneShape(profile.Root);
            gameAssembly = assembly;
            serializerType = exactSerializerType;
            serializeMethod = serialize;
            deserializeMethod = deserialize;
            h1ProbeReceipt = privateProbeReceipt;
            h1SerializerClosure = privateProbeClosure;
            h1ScannerProfile = scannerProfileIdentity;
            h1Fixture = privateFixture;
            h1ProbeFrameSha256 = privateProbeFrameSha256;
            h1ProbeFrameLength = privateProbeFrameLength;
        }

        /// <summary>Returns a fully defensive parser-profile copy.</summary>
        internal NativeSaveBinaryPreflight.Profile CopyPreflightProfile()
        {
            if (!IsCurrentSerializer()) return null;
            return new NativeSaveBinaryPreflight.Profile
            {
                HeaderToken = (byte[])headerToken.Clone(),
                Strings = new NativeSaveBinaryPreflight.StringProfile
                {
                    TableLayout = tableLayout,
                    RawLayout = rawLayout,
                    TableXorLowCharacters = tableXor,
                    RawXorLowCharacters = rawXor,
                    CharacterLayout = characterLayout,
                    XorCharacter = characterXor
                },
                Enums = enumEncoding,
                Root = CloneShape(root)
            };
        }

        internal bool IsCurrentSerializer()
        {
            try
            {
                return gameAssembly != null &&
                    ReferenceEquals(gameAssembly, typeof(GameSave).Assembly) &&
                    ReferenceEquals(serializerType, typeof(SmartSerializer)) &&
                    ReferenceEquals(serializeMethod,
                        FindSerializerMethod(serializerType, "Serialize")) &&
                    ReferenceEquals(deserializeMethod,
                        FindSerializerMethod(serializerType, "Deserialize")) &&
                    IsPrivateProbeReceiptCurrent();
            }
            catch (Exception) { return false; }
        }

        internal NativeBootstrapH1PrivateSerializerProbe.ProbeReceipt
            H1PrivateProbeReceipt => h1ProbeReceipt;

        internal bool IsCurrentH1PrivateProbe(
            NativeBootstrapH1SerializerClosureReceipt exactClosure)
        {
            return exactClosure != null &&
                ReferenceEquals(h1SerializerClosure, exactClosure) &&
                IsCurrentSerializer();
        }

        private bool IsPrivateProbeReceiptCurrent()
        {
            if (h1ProbeReceipt == null)
                return h1SerializerClosure == null && h1ScannerProfile == null &&
                    h1Fixture == null && h1ProbeFrameSha256 == null &&
                    h1ProbeFrameLength == 0;
            return h1SerializerClosure != null && h1ScannerProfile != null &&
                h1Fixture != null && h1Fixture.GetType() == typeof(GameSave) &&
                !ReferenceEquals(h1Fixture, h1ProbeReceipt.DecodedRoot) &&
                ReferenceEquals(h1ProbeReceipt.SerializerClosure,
                    h1SerializerClosure) &&
                ReferenceEquals(h1ProbeReceipt.ScannerProfileIdentity,
                    h1ScannerProfile) &&
                h1ProbeReceipt.DecodedRoot != null &&
                h1ProbeReceipt.DecodedRoot.GetType() == typeof(GameSave) &&
                h1ProbeReceipt.CompletedRecipeSlots == 32 &&
                h1ProbeReceipt.ExactFrameLength == h1ProbeFrameLength &&
                h1ProbeFrameLength >= NativeSaveBinaryPreflight.HeaderBytes +
                    sizeof(int) &&
                h1ProbeFrameLength <= NativeSaveBinaryPreflight.MaxBytes &&
                string.Equals(h1ProbeReceipt.ExactFrameSha256,
                    h1ProbeFrameSha256, StringComparison.Ordinal) &&
                IsSha256Hex(h1ProbeFrameSha256) &&
                NativeBootstrapH1SerializerClosureAdmission.IsCurrent(
                    h1SerializerClosure, out _);
        }

        internal static bool TryProbe(Func<bool> ownerStillCurrent,
            out NativeSerializerInitialGameSaveProfile profile,
            out string error)
        {
            profile = null;
            error = "detached initial GameSave serializer evidence has not been established";
            if (Interlocked.CompareExchange(ref probeActive, 1, 0) != 0)
            {
                error = "another initial GameSave serializer probe is active";
                return false;
            }
            try
            {
                return TryProbeCore(ownerStillCurrent, null, null, null, null,
                    out profile, out error);
            }
            catch (Exception exception)
            {
                profile = null;
                error = "detached initial GameSave serializer probing failed safely: " +
                    exception.GetType().Name;
                return false;
            }
            finally { Volatile.Write(ref probeActive, 0); }
        }

        internal static bool TryProbeH1(Func<bool> ownerStillCurrent,
            NativeBootstrapH1SerializerClosureReceipt exactClosure,
            out NativeSerializerInitialGameSaveProfile profile,
            out string error)
        {
            profile = null;
            error = "the Attempt-bound fixed H1 root serializer probe was not admitted";
            if (exactClosure == null ||
                !IsExactProductionFactory(
                    NativeCampaignBootstrapCoordinator.CreateNativeBootstrapH1ProbeFixture,
                    nameof(NativeCampaignBootstrapCoordinator.CreateNativeBootstrapH1ProbeFixture),
                    typeof(GameSave)) ||
                !IsExactProductionFactory(
                    NativeCampaignBootstrapCoordinator.CreateNativeBootstrapH1ProbeGameSave,
                    nameof(NativeCampaignBootstrapCoordinator.CreateNativeBootstrapH1ProbeGameSave),
                    typeof(GameSave)) ||
                !IsExactProductionFactory(
                    NativeCampaignBootstrapCoordinator.CreateNativeBootstrapH1ProbeItem,
                    nameof(NativeCampaignBootstrapCoordinator.CreateNativeBootstrapH1ProbeItem),
                    typeof(Item)))
            {
                error = "the fixed H1 root probe is missing its exact code-owned factory methods";
                return false;
            }
            if (Interlocked.CompareExchange(ref probeActive, 1, 0) != 0)
            {
                error = "another initial GameSave serializer probe is active";
                return false;
            }
            try
            {
                return TryProbeCore(ownerStillCurrent, exactClosure,
                    NativeCampaignBootstrapCoordinator.CreateNativeBootstrapH1ProbeFixture,
                    NativeCampaignBootstrapCoordinator.CreateNativeBootstrapH1ProbeGameSave,
                    NativeCampaignBootstrapCoordinator.CreateNativeBootstrapH1ProbeItem,
                    out profile, out error);
            }
            catch (Exception exception)
            {
                profile = null;
                error = "Attempt-bound initial H1 root probing failed safely: " +
                    exception.GetType().Name;
                return false;
            }
            finally { Volatile.Write(ref probeActive, 0); }
        }

        private static int probeActive;

        private static bool TryProbeCore(Func<bool> ownerStillCurrent,
            NativeBootstrapH1SerializerClosureReceipt h1Closure,
            Func<GameSave> h1FixtureFactory, Func<GameSave> h1RootFactory,
            Func<Item> h1ItemFactory,
            out NativeSerializerInitialGameSaveProfile profile,
            out string error)
        {
            profile = null;
            error = "fixed initial-only GameSave serializer framing was not proven";
            if (ownerStillCurrent == null || !IsOwnerCurrent(ownerStillCurrent) ||
                !NativeBootstrapMapBinaryFragment.TryValidateInitialGameSaveContractClosure(
                    out error))
                return false;

            Assembly assembly = typeof(GameSave).Assembly;
            Type exactSerializerType = typeof(SmartSerializer);
            MethodInfo serialize = FindSerializerMethod(exactSerializerType, "Serialize");
            MethodInfo deserialize = FindSerializerMethod(exactSerializerType, "Deserialize");
            if (serialize == null || deserialize == null ||
                !NativeInitialGameSaveShapeBuilder.TryBuild(assembly,
                    out NativeSaveBinaryPreflight.TypeShape root, out error))
                return false;

            if (!IsOwnerCurrent(ownerStillCurrent) ||
                !NativeSerializerWireProfileProbe.TryProbe(ownerStillCurrent,
                    out NativeSaveBinaryPreflight.Profile primitive,
                    out byte[] primitiveFrame, out error) || primitive == null ||
                primitiveFrame == null || !IsOwnerCurrent(ownerStillCurrent))
                return false;

            bool h1Probe = h1Closure != null;
            if (h1Probe && (!NativeBootstrapH1SerializerClosureAdmission.IsCurrent(
                    h1Closure, out error) || h1FixtureFactory == null ||
                h1RootFactory == null || h1ItemFactory == null))
                return false;

            if (h1Probe && !NativeCampaignBootstrapCoordinator
                    .TryArmNativeBootstrapH1ProbeFixtureDispatchClaim(
                        h1FixtureFactory.Method))
            {
                error = "the exact H1 code-owned fixture allocation edge could not be armed";
                return false;
            }
            // Keep the claim-to-factory edge callback-free. The factory
            // consumes it as its first operation, before owner or constructor
            // checks can re-enter another allocation path.
            GameSave fixture = h1Probe ? h1FixtureFactory() : new GameSave();
            InitialFixtureWritePermit fixtureWritePermit =
                TryCreateInitialFixtureWritePermit(fixture, ownerStillCurrent,
                    h1Probe ? h1Closure : null);
            if (fixture == null || fixture.GetType() != typeof(GameSave) ||
                fixtureWritePermit == null)
            {
                error = "a bounded code-owned initial GameSave fixture could not be created";
                return false;
            }
            bool fixtureInitialized;
            try { fixtureInitialized = InitializeCodeOwnedInitialFixture(fixture, fixtureWritePermit); }
            finally { fixtureWritePermit.Expire(); }
            if (!fixtureInitialized)
            {
                error = "a bounded code-owned initial GameSave fixture could not be created";
                return false;
            }

            if (!IsOwnerCurrent(ownerStillCurrent))
            {
                error = "the exact native owner changed before detached initial GameSave serialization";
                return false;
            }
            byte[] nativeFrame = SmartSerializer.Serialize<GameSave>(fixture);
            if (!IsOwnerCurrent(ownerStillCurrent) || !HasBoundedFrame(nativeFrame) ||
                !HasSameHeaderToken(primitiveFrame, nativeFrame))
            {
                error = "the detached initial GameSave root changed or its native header differs from the primitive probe";
                return false;
            }

            byte[] rootToken = new byte[NativeSaveBinaryPreflight.HeaderBytes - 8];
            Buffer.BlockCopy(nativeFrame, 8, rootToken, 0, rootToken.Length);
            var candidate = new NativeSaveBinaryPreflight.Profile
            {
                HeaderToken = rootToken,
                Strings = CloneStrings(primitive.Strings),
                Root = root,
                Enums = primitive.Enums
            };
            if (!NativeSaveBinaryPreflight.TryValidate(nativeFrame, candidate,
                    out error) || !IsOwnerCurrent(ownerStillCurrent))
            {
                if (string.IsNullOrEmpty(error))
                    error = "the detached initial GameSave frame did not pass its fixed root scanner";
                return false;
            }

            if (!IsOwnerCurrent(ownerStillCurrent))
            {
                error = "the exact native owner changed before detached initial GameSave deserialization";
                return false;
            }
            NativeBootstrapH1PrivateSerializerProbe.ProbeReceipt privateProbeReceipt = null;
            GameSave roundTrip;
            if (h1Probe)
            {
                if (!NativeBootstrapH1PrivateSerializerProbe
                        .TryDeserializeFixedInitialRoot(nativeFrame, candidate,
                            h1Closure, ownerStillCurrent, h1RootFactory,
                            h1ItemFactory, out roundTrip,
                            out privateProbeReceipt, out error) ||
                    privateProbeReceipt == null || roundTrip == null ||
                    !ReferenceEquals(privateProbeReceipt.DecodedRoot, roundTrip) ||
                    !ReferenceEquals(privateProbeReceipt.ScannerProfileIdentity,
                        candidate) ||
                    !ReferenceEquals(privateProbeReceipt.SerializerClosure,
                        h1Closure) || privateProbeReceipt.CompletedRecipeSlots != 32 ||
                    privateProbeReceipt.ExactFrameLength != nativeFrame.Length ||
                    !string.Equals(privateProbeReceipt.ExactFrameSha256,
                        ComputeSha256Hex(nativeFrame), StringComparison.Ordinal))
                {
                    if (string.IsNullOrEmpty(error))
                        error = "the fixed H1 root receipt did not bind the exact scanned frame and 32-slot decode";
                    return false;
                }
            }
            else roundTrip = SmartSerializer.Deserialize<GameSave>(nativeFrame);
            if (!IsOwnerCurrent(ownerStillCurrent) || roundTrip == null ||
                !ProbeFixtureMarkersMatch(fixture, roundTrip))
            {
                error = "the detached initial GameSave native round-trip changed its code-owned marker fields";
                return false;
            }

            if (!IsOwnerCurrent(ownerStillCurrent))
            {
                error = "the exact native owner changed before detached initial GameSave round-trip serialization";
                return false;
            }
            byte[] reserialized = SmartSerializer.Serialize<GameSave>(roundTrip);
            if (!IsOwnerCurrent(ownerStillCurrent) || reserialized == null ||
                !EqualBytes(nativeFrame, reserialized))
            {
                error = "the detached initial GameSave round-trip did not preserve its exact native frame";
                return false;
            }

            if (!NativeBootstrapInitialGameSaveBinary.TryCreateProbeFrame(
                    fixture, candidate, out byte[] modeledFrame, out error) ||
                modeledFrame == null || !NativeSaveBinaryPreflight.TryValidate(
                    modeledFrame, candidate, out error) ||
                !IsOwnerCurrent(ownerStillCurrent))
            {
                if (string.IsNullOrEmpty(error))
                    error = "the pure initial GameSave frame failed its detached root scanner";
                return false;
            }

            profile = new NativeSerializerInitialGameSaveProfile(candidate,
                assembly, exactSerializerType, serialize, deserialize,
                privateProbeReceipt, h1Probe ? h1Closure : null,
                h1Probe ? candidate : null, h1Probe ? fixture : null,
                h1Probe ? ComputeSha256Hex(nativeFrame) : null,
                h1Probe ? nativeFrame.Length : 0);
            if ((h1Probe
                    ? !profile.IsCurrentH1PrivateProbe(h1Closure)
                    : !profile.IsCurrentSerializer()) ||
                !IsOwnerCurrent(ownerStillCurrent))
            {
                profile = null;
                error = "the exact native owner or serializer identity changed after detached initial root proof";
                return false;
            }
            error = string.Empty;
            return true;
        }

        private static bool IsExactProductionFactory<T>(Func<T> factory,
            string exactName, Type exactReturnType)
        {
            if (factory == null || factory.Target != null ||
                string.IsNullOrEmpty(exactName) || exactReturnType == null)
                return false;
            try
            {
                MethodInfo method = factory.Method;
                MethodInfo exact = typeof(NativeCampaignBootstrapCoordinator).GetMethod(
                    exactName, BindingFlags.Static | BindingFlags.NonPublic);
                return method != null && method.IsStatic &&
                    !method.IsGenericMethod && !method.ContainsGenericParameters &&
                    method.ReturnType == exactReturnType &&
                    method.GetParameters().Length == 0 &&
                    method.Equals(exact) && ReferenceEquals(method.Module,
                        exact?.Module) && method.MetadataToken == exact?.MetadataToken &&
                    ReferenceEquals(method.DeclaringType, exact?.DeclaringType);
            }
            catch (Exception) { return false; }
        }

        private static string ComputeSha256Hex(byte[] bytes)
        {
            if (bytes == null) return string.Empty;
            using (SHA256 hash = SHA256.Create())
            {
                byte[] digest = hash.ComputeHash(bytes);
                char[] text = new char[digest.Length * 2];
                const string digits = "0123456789ABCDEF";
                for (int index = 0; index < digest.Length; index++)
                {
                    text[index * 2] = digits[digest[index] >> 4];
                    text[index * 2 + 1] = digits[digest[index] & 15];
                }
                return new string(text);
            }
        }

        private static bool IsSha256Hex(string value)
        {
            if (value == null || value.Length != 64) return false;
            for (int index = 0; index < value.Length; index++)
                if (!((value[index] >= '0' && value[index] <= '9') ||
                    (value[index] >= 'A' && value[index] <= 'F')))
                    return false;
            return true;
        }

        private sealed class InitialFixtureWritePermit
        {
            private readonly GameSave fixture;
            private readonly Func<bool> ownerStillCurrent;
            private readonly NativeBootstrapH1SerializerClosureReceipt h1Owner;
            private readonly int threadId;
            private int state;

            internal InitialFixtureWritePermit(GameSave exactFixture,
                Func<bool> exactOwner, NativeBootstrapH1SerializerClosureReceipt exactH1Owner,
                int exactThreadId)
            {
                fixture = exactFixture;
                ownerStillCurrent = exactOwner;
                h1Owner = exactH1Owner;
                threadId = exactThreadId;
            }

            internal bool TryConsumeFor(GameSave target)
            {
                if (!IsCurrentFor(target, expectedState: 0) ||
                    Interlocked.CompareExchange(ref state, 1, 0) != 0)
                    return false;

                // Recheck after consuming the claim. The last owner/H1 callback
                // can re-enter this exact permit and expire it, so the passive
                // tail must still observe the consumed state immediately before
                // the first fixture write.
                return IsCurrentFor(target, expectedState: 1);
            }

            internal void Expire() => Interlocked.Exchange(ref state, 2);

            private bool IsCurrentFor(GameSave target, int expectedState)
            {
                if (!IsPassiveCurrentFor(target, expectedState))
                    return false;
                if (!IsOwnerCurrent(ownerStillCurrent) ||
                    (h1Owner != null &&
                        !NativeBootstrapH1SerializerClosureAdmission.IsCurrent(
                            h1Owner, out _)))
                    return false;
                // Owner and closure checks can invoke callbacks. Close the exact
                // reference, live-root, thread and active-probe checks again after
                // those calls, immediately before the write claim is accepted.
                return IsPassiveCurrentFor(target, expectedState);
            }

            private bool IsPassiveCurrentFor(GameSave target, int expectedState)
            {
                return target != null && ReferenceEquals(target, fixture) &&
                    target.GetType() == typeof(GameSave) &&
                    !ReferenceEquals(target, MainGame.me?.save) &&
                    threadId == Thread.CurrentThread.ManagedThreadId &&
                    Volatile.Read(ref state) == expectedState &&
                    Volatile.Read(ref probeActive) == 1;
            }
        }

        private static InitialFixtureWritePermit TryCreateInitialFixtureWritePermit(
            GameSave exactFixture, Func<bool> exactOwner,
            NativeBootstrapH1SerializerClosureReceipt exactH1Owner)
        {
            if (exactFixture == null || exactFixture.GetType() != typeof(GameSave) ||
                ReferenceEquals(exactFixture, MainGame.me?.save) ||
                exactOwner == null || Volatile.Read(ref probeActive) != 1 ||
                !IsOwnerCurrent(exactOwner) ||
                (exactH1Owner != null &&
                    !NativeBootstrapH1SerializerClosureAdmission.IsCurrent(
                        exactH1Owner, out _)))
                return null;
            return new InitialFixtureWritePermit(exactFixture, exactOwner,
                exactH1Owner, Thread.CurrentThread.ManagedThreadId);
        }

        private static bool InitializeCodeOwnedInitialFixture(GameSave save,
            InitialFixtureWritePermit writePermit)
        {
            // The one-shot claim binds this exact freshly allocated fixture to the
            // active probe thread, current owner and (for H1) exact private closure.
            // Refusal happens before the first native-record write.
            if (save == null || save.GetType() != typeof(GameSave) ||
                writePermit == null || !writePermit.TryConsumeFor(save))
                return false;
            save.day = 31;
            save.dungeon_seed = 73109;
            save.has_global_craft_control = true;
            save.game_version = 17.25f;
            save.max_version = 17.5f;
            save.max_energy = 123;
            save.max_hp = 87;
            save.max_sanity = 66;
            save.player_position = new Vector3(17.25f, -3.5f, 90.125f);
            save.unique_id_iterator = 88442211L;
            save.map = new SerializableGameMap();

            FieldInfo environment = typeof(GameSave).GetField(
                "_environment_engine_data", BindingFlags.Instance |
                BindingFlags.NonPublic);
            FieldInfo time = typeof(GameSave).GetField(
                "_serialized_time_of_day", BindingFlags.Instance |
                BindingFlags.NonPublic);
            if (environment == null || environment.FieldType !=
                    typeof(EnvironmentEngine.EnvironmentEngineData) ||
                time == null || time.FieldType != typeof(TimeOfDay.SerializedTimeOfDay) ||
                save.map == null || save.map.GetType() != typeof(SerializableGameMap))
                return false;
            environment.SetValue(save, null);
            time.SetValue(save, null);

            FieldInfo unlocked = typeof(GameSave).GetField("unlocked_techs",
                BindingFlags.Instance | BindingFlags.Public);
            if (unlocked == null || unlocked.FieldType != typeof(List<string>))
                return false;
            if (unlocked.GetValue(save) == null)
                unlocked.SetValue(save, new List<string>());
            ((List<string>)unlocked.GetValue(save)).Add("initial-root-probe-tech");

            FieldInfo[] rootFields = typeof(GameSave).GetFields(
                BindingFlags.Instance | BindingFlags.Public |
                BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            for (int i = 0; i < rootFields.Length; i++)
            {
                FieldInfo field = rootFields[i];
                if (field.FieldType != typeof(CraftsInventory)) continue;
                object inventory = field.GetValue(save);
                if (inventory == null) continue;
                FieldInfo additional = typeof(CraftsInventory).GetField(
                    "additional_crafts", BindingFlags.Instance |
                    BindingFlags.Public | BindingFlags.NonPublic);
                if (additional == null || additional.FieldType !=
                        typeof(List<ObjectCraftDefinition>))
                    return false;
                additional.SetValue(inventory, null);
            }
            return true;
        }

        private static bool ProbeFixtureMarkersMatch(GameSave expected,
            GameSave actual)
        {
            if (expected == null || actual == null || actual.GetType() != typeof(GameSave) ||
                expected.day != actual.day || expected.dungeon_seed != actual.dungeon_seed ||
                expected.has_global_craft_control != actual.has_global_craft_control ||
                !expected.player_position.Equals(actual.player_position) ||
                expected.unique_id_iterator != actual.unique_id_iterator ||
                expected.map == null || expected.map.GetType() != typeof(SerializableGameMap) ||
                actual.map == null || actual.map.GetType() != typeof(SerializableGameMap))
                return false;
            FieldInfo environment = typeof(GameSave).GetField(
                "_environment_engine_data", BindingFlags.Instance |
                BindingFlags.NonPublic);
            FieldInfo time = typeof(GameSave).GetField(
                "_serialized_time_of_day", BindingFlags.Instance |
                BindingFlags.NonPublic);
            FieldInfo unlocked = typeof(GameSave).GetField("unlocked_techs",
                BindingFlags.Instance | BindingFlags.Public);
            return environment != null && time != null && unlocked != null &&
                environment.GetValue(actual) == null && time.GetValue(actual) == null &&
                unlocked.GetValue(actual) is List<string> values &&
                values.Contains("initial-root-probe-tech");
        }

        private static bool IsOwnerCurrent(Func<bool> ownerStillCurrent)
        {
            if (ownerStillCurrent == null) return true;
            try { return ownerStillCurrent(); }
            catch (Exception) { return false; }
        }

        private static MethodInfo FindSerializerMethod(Type type, string name)
        {
            MethodInfo[] methods = type.GetMethods(BindingFlags.Static |
                BindingFlags.Public | BindingFlags.NonPublic);
            for (int i = 0; i < methods.Length; i++)
                if (methods[i].Name == name && methods[i].IsGenericMethodDefinition &&
                    methods[i].GetGenericArguments().Length == 1 &&
                    methods[i].GetParameters().Length == 1)
                    return methods[i];
            return null;
        }

        private static bool HasBoundedFrame(byte[] bytes) => bytes != null &&
            bytes.Length >= NativeSaveBinaryPreflight.HeaderBytes + sizeof(int) &&
            bytes.Length <= NativeSaveBinaryPreflight.MaxBytes;

        private static bool HasSameHeaderToken(byte[] first, byte[] second)
        {
            if (!HasBoundedFrame(first) || !HasBoundedFrame(second)) return false;
            for (int i = 8; i < NativeSaveBinaryPreflight.HeaderBytes; i++)
                if (first[i] != second[i]) return false;
            return true;
        }

        private static bool EqualBytes(byte[] first, byte[] second)
        {
            if (first == null || second == null || first.Length != second.Length)
                return false;
            for (int i = 0; i < first.Length; i++)
                if (first[i] != second[i]) return false;
            return true;
        }

        private static NativeSaveBinaryPreflight.StringProfile CloneStrings(
            NativeSaveBinaryPreflight.StringProfile value)
        {
            if (value == null) return null;
            return new NativeSaveBinaryPreflight.StringProfile
            {
                TableLayout = value.TableLayout,
                RawLayout = value.RawLayout,
                TableXorLowCharacters = value.TableXorLowCharacters,
                RawXorLowCharacters = value.RawXorLowCharacters,
                CharacterLayout = value.CharacterLayout,
                XorCharacter = value.XorCharacter
            };
        }

        private static NativeSaveBinaryPreflight.TypeShape CloneShape(
            NativeSaveBinaryPreflight.TypeShape source)
        {
            return CloneShape(source,
                new Dictionary<NativeSaveBinaryPreflight.TypeShape,
                    NativeSaveBinaryPreflight.TypeShape>());
        }

        private static NativeSaveBinaryPreflight.TypeShape CloneShape(
            NativeSaveBinaryPreflight.TypeShape source,
            Dictionary<NativeSaveBinaryPreflight.TypeShape,
                NativeSaveBinaryPreflight.TypeShape> copies)
        {
            if (source == null) return null;
            if (copies.TryGetValue(source, out var existing)) return existing;
            var copy = new NativeSaveBinaryPreflight.TypeShape { Name = source.Name };
            copies.Add(source, copy);
            foreach (KeyValuePair<int, NativeSaveBinaryPreflight.FieldShape> pair in
                source.Fields)
            {
                NativeSaveBinaryPreflight.FieldShape field =
                    CloneField(pair.Value, copies);
                if (!copy.TryAddField(field))
                    throw new InvalidOperationException("The detached root schema contains a duplicate field.");
            }
            foreach (int hash in source.OptionalHashes) copy.OptionalHashes.Add(hash);
            return copy;
        }

        private static NativeSaveBinaryPreflight.FieldShape CloneField(
            NativeSaveBinaryPreflight.FieldShape source,
            Dictionary<NativeSaveBinaryPreflight.TypeShape,
                NativeSaveBinaryPreflight.TypeShape> copies)
        {
            if (source == null) return null;
            return new NativeSaveBinaryPreflight.FieldShape
            {
                Name = source.Name,
                Hash = source.Hash,
                Kind = source.Kind,
                EnumType = source.EnumType,
                Record = CloneShape(source.Record, copies),
                Element = CloneField(source.Element, copies),
                ValidateText = source.ValidateText,
                MaximumItems = source.MaximumItems,
                AllowNull = source.AllowNull,
                AllowJson = source.AllowJson,
                JsonObject = CloneShape(source.JsonObject, copies)
            };
        }
    }
}
