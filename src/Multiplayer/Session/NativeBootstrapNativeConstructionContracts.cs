using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Reflection;
using System.Reflection.Emit;
using System.Security.Cryptography;
using System.Text;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// H1's raw backing-image construction evidence. This is deliberately
    /// distinct from the legacy executable/no-patch graph: some backing
    /// members are represented by exact raw-image semantics because H1
    /// replaces their callsites with owned adapters.
    /// </summary>
    internal sealed class NativeBootstrapH1ConstructionBackingEvidence
    {
        private readonly ReadOnlyCollection<MethodBase> rawBackingMethods;
        private readonly ReadOnlyCollection<Type> typesWithoutTypeInitializer;
        private readonly ReadOnlyCollection<MethodBase> presentNativeTypeInitializers;
        private readonly ReadOnlyCollection<MethodBase> trustedEngineMethods;

        internal NativeBootstrapNativeConstructionImageAdmissionReceipt
            ImageAdmissionReceipt { get; }
        internal IReadOnlyList<MethodBase> RawBackingMethods => rawBackingMethods;
        internal IReadOnlyList<Type> TypesWithoutTypeInitializer =>
            typesWithoutTypeInitializer;
        internal IReadOnlyList<MethodBase> PresentNativeTypeInitializers =>
            presentNativeTypeInitializers;
        internal IReadOnlyList<MethodBase> TrustedEngineMethods => trustedEngineMethods;

        internal NativeBootstrapH1ConstructionBackingEvidence(MethodBase[] rawMethods,
            Type[] typesWithoutInitializer, MethodBase[] presentInitializers,
            MethodBase[] engineMethods,
            NativeBootstrapNativeConstructionImageAdmissionReceipt imageAdmissionReceipt)
        {
            rawBackingMethods = new ReadOnlyCollection<MethodBase>(
                (MethodBase[])(rawMethods ?? throw new ArgumentNullException(
                    nameof(rawMethods))).Clone());
            typesWithoutTypeInitializer = new ReadOnlyCollection<Type>(
                (Type[])(typesWithoutInitializer ?? throw new ArgumentNullException(
                    nameof(typesWithoutInitializer))).Clone());
            presentNativeTypeInitializers = new ReadOnlyCollection<MethodBase>(
                (MethodBase[])(presentInitializers ?? throw new ArgumentNullException(
                    nameof(presentInitializers))).Clone());
            trustedEngineMethods = new ReadOnlyCollection<MethodBase>(
                (MethodBase[])(engineMethods ?? throw new ArgumentNullException(
                    nameof(engineMethods))).Clone());
            ImageAdmissionReceipt = imageAdmissionReceipt ??
                throw new ArgumentNullException(nameof(imageAdmissionReceipt));
        }
    }

    internal sealed class NativeBootstrapNativeConstructionGraph
    {
        private readonly ReadOnlyCollection<MethodBase> executableNativeMethods;
        private readonly ReadOnlyCollection<Type> typesWithoutTypeInitializer;
        private readonly ReadOnlyCollection<MethodBase> presentNativeTypeInitializers;
        private readonly ReadOnlyCollection<MethodBase> trustedEngineMethods;
        internal NativeBootstrapNativeConstructionImageAdmissionReceipt
            ImageAdmissionReceipt { get; }

        internal IReadOnlyList<MethodBase> ExecutableNativeMethods => executableNativeMethods;
        internal IReadOnlyList<Type> TypesWithoutTypeInitializer => typesWithoutTypeInitializer;
        internal IReadOnlyList<MethodBase> PresentNativeTypeInitializers => presentNativeTypeInitializers;
        internal IReadOnlyList<MethodBase> TrustedEngineMethods => trustedEngineMethods;

        internal NativeBootstrapNativeConstructionGraph(MethodBase[] executableMethods,
            Type[] typesWithoutInitializer, MethodBase[] presentInitializers,
            MethodBase[] engineMethods,
            NativeBootstrapNativeConstructionImageAdmissionReceipt imageAdmissionReceipt)
        {
            executableNativeMethods = new ReadOnlyCollection<MethodBase>(
                (MethodBase[])executableMethods.Clone());
            typesWithoutTypeInitializer = new ReadOnlyCollection<Type>(
                (Type[])typesWithoutInitializer.Clone());
            presentNativeTypeInitializers = new ReadOnlyCollection<MethodBase>(
                (MethodBase[])presentInitializers.Clone());
            trustedEngineMethods = new ReadOnlyCollection<MethodBase>(
                (MethodBase[])engineMethods.Clone());
            ImageAdmissionReceipt = imageAdmissionReceipt ??
                throw new ArgumentNullException(nameof(imageAdmissionReceipt));
        }
    }

    /// <summary>
    /// Passively validates the finite native construction closure used by the
    /// new-game metadata boundary. This describes exact inspected metadata; it
    /// does not execute native code or grant construction/publication authority.
    /// </summary>
    internal static class NativeBootstrapNativeConstructionContracts
    {
        private const BindingFlags DeclaredInstance = BindingFlags.Instance |
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        private const BindingFlags DeclaredStatic = BindingFlags.Static |
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

        private static readonly Dictionary<short, OpCode> OpCodesByValue =
            CreateOpCodeMap();

        private static readonly string[] NativeTypeNamesWithoutInitializer =
        {
            "Item",
            "GameRes",
            "QuestSystem",
            "AchievementsSystem",
            "SerializableGameMap",
            "CraftsInventory",
            "SavedDungeonsList",
            "SavedWorkersList",
            "PlayersTavernEngine",
            "DLCRefugees.RefugeeCampData",
            "DLCRefugees.RefugeeInfo",
            "GameLogics",
            "KnownNPCList",
        };

        // Complete normalized IL profile SHA-256 values are pinned after the
        // independent fixture source has been compiled. They cover body flags,
        // locals, exception clauses, every opcode and operand, branch targets,
        // literals, and exact resolved member/type identities.
        private static readonly string[] ExpectedProfileHashes =
        {
            "C08656860EA263CFE62A933374BDFBBA862343624CE1C85773CD5A0DF6BA267C",
            "7E69557E0A47CBD68DC6867F177E99BE3FA0E6F8A85F3A40DA404D7B41C062D6",
            "FBE5927CF18D8624C8BC3E29E722FC051B1FFE1497C4F3E97B1B8EB0AFF3EA12",
            "C349687212396D638D73872F7150633E8F1B2B2D81A7898B0A9F9A0B28833394",
            "7FE6AD608967837CF5EC20BE82B3812F7FD22B4F635C39C1B2569816D057B9FC",
            "89F068FC9C92A8C3FEA4FAA1000BF941DBEF81B9A9AC40C83AD0D119C1F26737",
            "271A730A4978EC4B9651FFDE7D247C59065FCB81799D3E4F8C7D31F89D9F0A73",
            "0807F14432BBAAF4EF1998B4E15638494E0470B18AF6E6686299E3842271835A",
            "08BD20C34BCB27C4E62EC7439F07CC68C0F9051BAF59818FEEC3E8AF1FB16BAC",
            "8539BC10709CF56878915C54352D7663C2C23A88D65E7A16F763070BC69673BB",
            "C691C053586ED96A31CA77B2BE1C85B0DBD78E0B9190A58B0EC31B1A3DD1541B",
            "D4FFDE5ED5E0860F6EE106400889EFEF5996C4458EA391BA395B2650394A271E",
            "EBAC9504261999E76421847914DC9767F5A46E558B66A2DE4630D19FBBED0A55",
            "8076E37DF8DE537F2DFF2370818C8CE4D02E8E1B733A96F9F8A700E62C2D86A0",
            "FF2C73B7F71FDE9DA1970EFDE81CFE616CB28079A59366F0DFFDB24763DA9E48",
            "755F480079A7EA070942B05EDA8A7B6AB08981FEA248C18DC54F539184B52BF2",
            "0DF92F313340F1BBBD29AEBE02D1B1AE861B2E2FF085E77C98133CC7ABA3777C",
            "3D952B19BD4A2B19CD58D48D407835112B9B20C4C7CB7B26EDB8AA0C39AA358B",
            "208AC9ACE0E921E0EAD773A542B87E18005D8816C7013209A29616DA2810B7D4",
            "D357692A0450BBF6DF1FC6139C1DEB293507B5B24ED24601C1199C697B1B29CC",
            "F57FD8F54AFD96C24005BA2080D76D9F5893D9A769C17261AC715A1D40B53F73",
        };

        private sealed class TargetRole
        {
            internal readonly string Name;
            internal readonly Type DeclaringType;
            internal readonly string MemberName;
            internal readonly Type ReturnType;
            internal readonly Type[] ParameterTypes;
            internal readonly bool IsStatic;
            internal readonly bool IsPublic;
            internal MethodBase Method;

            internal TargetRole(string name, Type declaringType, string memberName,
                Type returnType, Type[] parameterTypes, bool isStatic, bool isPublic)
            {
                Name = name;
                DeclaringType = declaringType;
                MemberName = memberName;
                ReturnType = returnType;
                ParameterTypes = parameterTypes;
                IsStatic = isStatic;
                IsPublic = isPublic;
            }
        }

        private enum TargetResolutionPolicy
        {
            StrictExecutableGraph,
            H1RawBacking
        }

        private sealed class DecodedInstruction
        {
            internal int Offset;
            internal int EndOffset;
            internal OpCode Code;
            internal string Operand;
            internal int[] BranchTargetOffsets;
        }

        internal static bool TryValidate(Assembly nativeAssembly, out string error)
        {
            return TryValidate(nativeAssembly, out NativeBootstrapNativeConstructionGraph ignored,
                out error);
        }

        internal static bool TryValidate(Assembly nativeAssembly,
            out NativeBootstrapNativeConstructionGraph graph, out string error)
        {
            NativeBootstrapNativeConstructionMetadataSnapshot metadataSnapshot;
            bool admitted = TryValidateWithMetadataSnapshot(nativeAssembly, out graph,
                out metadataSnapshot, out error);
            if (metadataSnapshot != null) metadataSnapshot.Dispose();
            return admitted;
        }

        /// <summary>
        /// Validates the native construction graph and transfers the still-open
        /// exact metadata snapshot to a caller that must profile additional
        /// members before checking and disposing that snapshot.
        /// </summary>
        internal static bool TryValidateWithMetadataSnapshot(Assembly nativeAssembly,
            out NativeBootstrapNativeConstructionGraph graph,
            out NativeBootstrapNativeConstructionMetadataSnapshot admittedSnapshot,
            out string error)
        {
            graph = null;
            if (!TryValidateNativeConstructionSurface(nativeAssembly,
                    out MethodBase[] executableMethods,
                    out Type[] withoutInitializers,
                    out MethodBase[] presentInitializers,
                    out MethodBase[] trustedEngineMethods,
                    out admittedSnapshot, out error))
                return false;
            try
            {
                graph = new NativeBootstrapNativeConstructionGraph(executableMethods,
                    withoutInitializers, presentInitializers, trustedEngineMethods,
                    admittedSnapshot.CreateAdmissionReceipt());
                return true;
            }
            catch (Exception exception)
            {
                admittedSnapshot.Dispose();
                admittedSnapshot = null;
                graph = null;
                error = "native construction graph evidence could not be retained: " +
                    exception.GetType().FullName;
                return false;
            }
        }

        /// <summary>
        /// Builds H1's distinct raw-backing construction evidence. It shares
        /// the passive metadata/profile validator with the legacy strict graph,
        /// but never creates or returns a NativeBootstrapNativeConstructionGraph.
        /// </summary>
        internal static bool TryValidateH1Backing(Assembly nativeAssembly,
            out NativeBootstrapH1ConstructionBackingEvidence evidence,
            out string error)
        {
            evidence = null;
            if (!TryValidateH1RawBackingSurface(nativeAssembly,
                    out MethodBase[] rawMethods,
                    out Type[] typesWithoutInitializer,
                    out MethodBase[] presentInitializers,
                    out MethodBase[] trustedEngineMethods,
                    out NativeBootstrapNativeConstructionMetadataSnapshot snapshot,
                    out error))
                return false;
            try
            {
                evidence = new NativeBootstrapH1ConstructionBackingEvidence(
                    rawMethods, typesWithoutInitializer, presentInitializers,
                    trustedEngineMethods, snapshot.CreateAdmissionReceipt());
                error = string.Empty;
                return true;
            }
            catch (Exception exception)
            {
                evidence = null;
                error = "H1 construction backing evidence could not be retained: " +
                    exception.GetType().FullName;
                return false;
            }
            finally { snapshot.Dispose(); }
        }

        /// <summary>
        /// H1 backing admission reads the reviewed immutable native and Unity
        /// images directly. Native construction roles are bound by exact
        /// signature/metadata and raw-image identity, without profiling their
        /// reflected live bodies or requiring their implementation flags to
        /// remain unpatched. The separate conservative Unity primitive gate
        /// still checks the reviewed Vector2 constructor profile and
        /// Clamp01 implementation metadata; these are not H1 construction
        /// execution or no-patch evidence.
        /// </summary>
        private static bool TryValidateH1RawBackingSurface(Assembly nativeAssembly,
            out MethodBase[] rawMethods,
            out Type[] typesWithoutInitializer,
            out MethodBase[] presentInitializers,
            out MethodBase[] trustedEngineMethods,
            out NativeBootstrapNativeConstructionMetadataSnapshot admittedSnapshot,
            out string error)
        {
            rawMethods = null;
            typesWithoutInitializer = null;
            presentInitializers = null;
            trustedEngineMethods = null;
            admittedSnapshot = null;
            error = "H1 raw native construction backing metadata is unavailable";
            NativeBootstrapNativeConstructionMetadataSnapshot snapshot = null;
            try
            {
                if (nativeAssembly == null ||
                    !NativeBootstrapNativeConstructionMetadataPreflight.TryOpenAndValidate(
                        nativeAssembly, out snapshot, out error))
                    return false;
                Assembly unityAssembly = snapshot.UnityAssembly;
                if (!snapshot.MatchesImageSha256(nativeAssembly,
                        NativeBootstrapInstalledImageProfiles
                            .NativeAssemblyCSharpSha256) ||
                    !NativeBootstrapInstalledImageProfiles.MatchesUnityCoreImage(
                        snapshot, unityAssembly))
                {
                    error = "H1 raw construction backing is not the reviewed native/Unity image pair";
                    return false;
                }
                if (!snapshot.IsStable(out error) ||
                    !TryResolveUnityPrimitives(unityAssembly, snapshot,
                        out MethodBase vector2Constructor,
                        out MethodBase clamp01Method, out error) ||
                    !TryResolveNativeTypes(nativeAssembly,
                        out Dictionary<string, Type> types, out error) ||
                    !TryResolveH1BackingTargets(types, snapshot,
                        out TargetRole[] targets, out error) ||
                    !TryValidateTypeInitializerSurface(types,
                        out Type[] withoutInitializers,
                        out MethodBase[] initializers, out error))
                    return false;

                for (int index = 0; index < initializers.Length; index++)
                {
                    int targetIndex = targets.Length - initializers.Length + index;
                    if (targetIndex < 0 ||
                        !initializers[index].Equals(targets[targetIndex].Method))
                    {
                        error = "H1 raw type-initializer identity changed during resolution";
                        return false;
                    }
                    initializers[index] = targets[targetIndex].Method;
                }
                if (vector2Constructor == null || clamp01Method == null ||
                    !snapshot.IsStable(out error))
                {
                    if (string.IsNullOrEmpty(error))
                        error = "H1 raw backing changed during native method identity resolution";
                    return false;
                }

                rawMethods = new MethodBase[targets.Length];
                for (int index = 0; index < targets.Length; index++)
                    rawMethods[index] = targets[index].Method;
                typesWithoutInitializer = withoutInitializers;
                presentInitializers = initializers;
                trustedEngineMethods = new[] { vector2Constructor, clamp01Method };
                admittedSnapshot = snapshot;
                snapshot = null;
                error = string.Empty;
                return true;
            }
            catch (Exception exception)
            {
                rawMethods = null;
                typesWithoutInitializer = null;
                presentInitializers = null;
                trustedEngineMethods = null;
                admittedSnapshot = null;
                error = "H1 raw construction backing could not be inspected safely: " +
                    exception.GetType().FullName;
                return false;
            }
            finally { snapshot?.Dispose(); }
        }

        private static bool TryValidateNativeConstructionSurface(Assembly nativeAssembly,
            out MethodBase[] executableMethods,
            out Type[] typesWithoutInitializer,
            out MethodBase[] presentInitializers,
            out MethodBase[] trustedEngineMethods,
            out NativeBootstrapNativeConstructionMetadataSnapshot admittedSnapshot,
            out string error)
        {
            executableMethods = null;
            typesWithoutInitializer = null;
            presentInitializers = null;
            trustedEngineMethods = null;
            admittedSnapshot = null;
            error = "native construction metadata is unavailable";
            NativeBootstrapNativeConstructionMetadataSnapshot metadataSnapshot = null;
            try
            {
                if (nativeAssembly == null)
                {
                    error = "native construction assembly is unavailable";
                    return false;
                }

                if (!NativeBootstrapNativeConstructionMetadataPreflight.TryOpenAndValidate(
                        nativeAssembly, out metadataSnapshot, out error))
                    return false;
                if (!metadataSnapshot.IsStable(out error))
                {
                    error = "native construction metadata snapshot changed before reflection profiling";
                    return false;
                }
                Assembly unityAssembly = metadataSnapshot.UnityAssembly;

                if (!TryResolveUnityPrimitives(unityAssembly,
                        metadataSnapshot,
                        out MethodBase vector2Constructor, out MethodBase clamp01Method,
                        out error))
                    return false;

                if (!TryResolveNativeTypes(nativeAssembly, out Dictionary<string, Type> types,
                        out error))
                    return false;
                if (!TryResolveTargets(types, metadataSnapshot,
                        out TargetRole[] targets, out error))
                    return false;
                if (!TryValidateTypeInitializerSurface(types,
                        out Type[] withoutInitializers,
                        out presentInitializers, out error))
                    return false;

                executableMethods = new MethodBase[targets.Length];
                for (int index = 0; index < targets.Length; index++)
                {
                    TargetRole target = targets[index];
                    if (!TryComputeProfileHash(target.Method, nativeAssembly, unityAssembly,
                            metadataSnapshot,
                            out string actualHash, out error))
                    {
                        error = target.Name + ": " + error;
                        return false;
                    }

                    string expectedHash = ExpectedProfileHashes[index];
                    if (expectedHash.StartsWith("PENDING_", StringComparison.Ordinal) ||
                        !string.Equals(actualHash, expectedHash, StringComparison.Ordinal))
                    {
                        error = target.Name + " body profile changed or is not pinned";
                        return false;
                    }
                    executableMethods[index] = target.Method;
                }

                // Unity leaves stay separate from native patch targets. The
                // Vector2 construction occurs in LazyConsts..cctor; Clamp01 is
                // called by the profiled Item.set_durability body.
                if (vector2Constructor == null || clamp01Method == null)
                {
                    error = "trusted UnityEngine.Vector2 constructor is unavailable";
                    return false;
                }

                for (int index = 0; index < presentInitializers.Length; index++)
                {
                    int targetIndex = targets.Length - presentInitializers.Length + index;
                    if (!presentInitializers[index].Equals(targets[targetIndex].Method))
                    {
                        error = "type-initializer identity changed during passive resolution";
                        return false;
                    }
                    presentInitializers[index] = targets[targetIndex].Method;
                }

                if (!metadataSnapshot.IsStable(out error))
                {
                    error = "native construction backing image changed during validation";
                    return false;
                }

                typesWithoutInitializer = withoutInitializers;
                trustedEngineMethods = new[] { vector2Constructor, clamp01Method };
                admittedSnapshot = metadataSnapshot;
                metadataSnapshot = null;
                error = null;
                return true;
            }
            catch (Exception exception)
            {
                executableMethods = null;
                typesWithoutInitializer = null;
                presentInitializers = null;
                trustedEngineMethods = null;
                admittedSnapshot = null;
                error = "native construction metadata could not be inspected safely: " +
                    exception.GetType().FullName;
                return false;
            }
            finally
            {
                if (metadataSnapshot != null) metadataSnapshot.Dispose();
            }
        }

        private static bool TryResolveUnityPrimitives(Assembly unityAssembly,
            NativeBootstrapNativeConstructionMetadataSnapshot metadataSnapshot,
            out MethodBase vector2Constructor,
            out MethodBase clamp01Method, out string error)
        {
            vector2Constructor = null;
            clamp01Method = null;
            error = "the exact UnityEngine.CoreModule reference is unavailable";
            if (unityAssembly == null) return false;

            Type vectorType = unityAssembly.GetType("UnityEngine.Vector2", false, false);
            if (vectorType == null || !ReferenceEquals(vectorType.Assembly, unityAssembly) ||
                !ReferenceEquals(vectorType.Module, unityAssembly.ManifestModule) ||
                !vectorType.IsValueType || vectorType.IsEnum || vectorType.IsGenericType ||
                vectorType.ContainsGenericParameters)
            {
                error = "UnityEngine.Vector2 does not have the exact trusted value-type identity";
                return false;
            }
            vector2Constructor = vectorType.GetConstructor(DeclaredInstance, null,
                new[] { typeof(float), typeof(float) }, null);
            if (vector2Constructor == null || vector2Constructor.IsStatic ||
                vector2Constructor.IsGenericMethod ||
                vector2Constructor.DeclaringType != vectorType ||
                vector2Constructor.Attributes != (MethodAttributes.Public |
                    MethodAttributes.HideBySig | MethodAttributes.SpecialName |
                    MethodAttributes.RTSpecialName) ||
                !HasReviewedVector2ConstructorImplementation(vector2Constructor,
                    unityAssembly) ||
                !TryNormalizeMethodReturnAttributes(vector2Constructor,
                    ParameterAttributes.None, metadataSnapshot, out _) ||
                !HasNoMethodCustomModifiers(vector2Constructor, metadataSnapshot) ||
                vector2Constructor.GetParameters().Length != 2 ||
                vector2Constructor.GetParameters()[0].ParameterType != typeof(float) ||
                vector2Constructor.GetParameters()[1].ParameterType != typeof(float) ||
                ((ConstructorInfo)vector2Constructor).CallingConvention !=
                    (CallingConventions.Standard | CallingConventions.HasThis))
            {
                vector2Constructor = null;
                error = "UnityEngine.Vector2(float,float) has an unexpected exact signature";
                return false;
            }

            Type mathfType = unityAssembly.GetType("UnityEngine.Mathf", false, false);
            if (mathfType == null || !ReferenceEquals(mathfType.Assembly, unityAssembly) ||
                !ReferenceEquals(mathfType.Module, unityAssembly.ManifestModule) ||
                mathfType.IsGenericType || mathfType.ContainsGenericParameters)
            {
                error = "UnityEngine.Mathf does not have the exact trusted type identity";
                return false;
            }
            MethodInfo clamp = mathfType.GetMethod("Clamp01", DeclaredStatic, null,
                new[] { typeof(float) }, null);
            if (clamp == null || clamp.DeclaringType != mathfType || !clamp.IsStatic ||
                !clamp.IsPublic || clamp.IsGenericMethod || clamp.ContainsGenericParameters ||
                clamp.ReturnType != typeof(float) ||
                clamp.CallingConvention != CallingConventions.Standard ||
                clamp.Attributes != (MethodAttributes.Public | MethodAttributes.Static |
                    MethodAttributes.HideBySig) ||
                clamp.GetMethodImplementationFlags() != MethodImplAttributes.IL ||
                clamp.GetParameters().Length != 1 ||
                clamp.GetParameters()[0].ParameterType != typeof(float) ||
                clamp.GetParameters()[0].Attributes != ParameterAttributes.None ||
                !TryNormalizeMethodReturnAttributes(clamp,
                    clamp.ReturnParameter.Attributes, metadataSnapshot, out _) ||
                !HasNoMethodCustomModifiers(clamp, metadataSnapshot))
            {
                error = "UnityEngine.Mathf.Clamp01(float) has an unexpected exact signature";
                return false;
            }
            clamp01Method = clamp;
            error = null;
            return true;
        }

        private static bool HasReviewedVector2ConstructorImplementation(
            MethodBase constructor, Assembly unityAssembly)
        {
            MethodImplAttributes implementation =
                constructor.GetMethodImplementationFlags();
            if (implementation == MethodImplAttributes.IL) return true;
            if (implementation != (MethodImplAttributes.IL |
                    MethodImplAttributes.AggressiveInlining))
                return false;

            // The installed Unity CoreModule marks this one value-type leaf
            // AggressiveInlining. Admit only its reviewed complete profile:
            // one nop, two exact field stores to Vector2.x/y, no calls,
            // branches, locals, handlers, or other instructions. Operands are
            // resolved from the already-bound Unity module, never loaded by a
            // resolver. This is separate from the unmarked portable fixture
            // contract and does not relax any other method's implementation
            // flags.
            try
            {
                Type vectorType = constructor.DeclaringType;
                if (unityAssembly == null || vectorType == null ||
                    !ReferenceEquals(vectorType.Assembly, unityAssembly) ||
                    !ReferenceEquals(constructor.Module, unityAssembly.ManifestModule))
                    return false;
                MethodBody body = constructor.GetMethodBody();
                if (body == null || body.MaxStackSize != 8 || body.InitLocals ||
                    body.LocalVariables.Count != 0 ||
                    body.ExceptionHandlingClauses.Count != 0)
                    return false;
                byte[] il = body.GetILAsByteArray();
                if (il == null || il.Length != 16 || il[0] != 0x00 ||
                    il[1] != 0x02 || il[2] != 0x03 || il[3] != 0x7D ||
                    il[8] != 0x02 || il[9] != 0x04 || il[10] != 0x7D ||
                    il[15] != 0x2A)
                    return false;

                FieldInfo x = constructor.Module.ResolveField(BitConverter.ToInt32(il, 4));
                FieldInfo y = constructor.Module.ResolveField(BitConverter.ToInt32(il, 11));
                if (!IsReviewedVectorField(x, vectorType, "x") ||
                    !IsReviewedVectorField(y, vectorType, "y"))
                    return false;

                string profile = "UnityEngine.Vector2::.ctor|impl=" +
                    ((int)implementation).ToString(CultureInfo.InvariantCulture) +
                    "|attrs=" + ((int)constructor.Attributes).ToString(
                        CultureInfo.InvariantCulture) +
                    "|cc=" + ((int)constructor.CallingConvention).ToString(
                        CultureInfo.InvariantCulture) +
                    "|return=core:System.Void|params=core:System.Single,core:System.Single|" +
                    "maxstack=" + body.MaxStackSize.ToString(CultureInfo.InvariantCulture) +
                    "|initlocals=" + (body.InitLocals ? "1" : "0") +
                    "|locals=" + body.LocalVariables.Count.ToString(
                        CultureInfo.InvariantCulture) +
                    "|eh=" + body.ExceptionHandlingClauses.Count.ToString(
                        CultureInfo.InvariantCulture) +
                    "|il=00,02,03,7D:unity:UnityEngine.Vector2::" + x.Name +
                    ":core:System.Single,02,04,7D:unity:UnityEngine.Vector2::" +
                    y.Name + ":core:System.Single,2A";
                string hash = ProfileSha256(profile);
                return string.Equals(hash,
                    "D26069265BC2FCD6B1A28B48337BF8E122976020CFD18C3DBF61EC5162B908A4",
                    StringComparison.Ordinal);
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool IsReviewedVectorField(FieldInfo field, Type vectorType,
            string expectedName)
        {
            return field != null && field.Name == expectedName &&
                field.DeclaringType == vectorType && field.FieldType == typeof(float) &&
                !field.IsStatic && field.IsPublic && !field.IsInitOnly &&
                !field.IsLiteral && field.GetRequiredCustomModifiers().Length == 0 &&
                field.GetOptionalCustomModifiers().Length == 0;
        }

        private static string ProfileSha256(string canonical)
        {
            using (SHA256 algorithm = SHA256.Create())
            {
                byte[] hash = algorithm.ComputeHash(Encoding.UTF8.GetBytes(canonical));
                var builder = new StringBuilder(hash.Length * 2);
                for (int index = 0; index < hash.Length; index++)
                    builder.Append(hash[index].ToString("X2", CultureInfo.InvariantCulture));
                return builder.ToString();
            }
        }

        private static bool TryResolveNativeTypes(Assembly nativeAssembly,
            out Dictionary<string, Type> types, out string error)
        {
            types = new Dictionary<string, Type>(StringComparer.Ordinal);
            error = "a native construction type is missing or has a different assembly identity";
            string[] names =
            {
                "Item", "SmartExpression", "GameRes", "QuestSystem",
                "AchievementsSystem", "SerializableGameMap", "CraftsInventory",
                "SavedDungeonsList", "SavedWorkersList", "PlayersTavernEngine",
                "DLCRefugees.RefugeeCampData", "DLCRefugees.RefugeeInfo",
                "GameLogics", "KnownNPCList", "ItemDefinition", "QuestState",
                "QuestDefinition", "SerializableWGO", "MobSpawner",
                "SerializedTechPointDrop", "ObjectCraftDefinition", "CraftDefinition",
                "DungeonGenerator.SavedDungeon", "Worker", "WorldGameObject", "LogicData", "KnownNPC",
                "LazyConsts",
            };
            for (int index = 0; index < names.Length; index++)
            {
                Type type = nativeAssembly.GetType(names[index], false, false);
                if (type == null || !ReferenceEquals(type.Assembly, nativeAssembly) ||
                    !ReferenceEquals(type.Module, nativeAssembly.ManifestModule) ||
                    type.IsGenericType || type.ContainsGenericParameters ||
                    type.IsGenericTypeDefinition)
                {
                    error = "native type identity does not match " + names[index];
                    types.Clear();
                    return false;
                }
                types.Add(names[index], type);
            }

            Type mobSpawner = types["MobSpawner"];
            Type nestedSpawner = mobSpawner.GetNestedType("SerializableSpawner",
                BindingFlags.Public | BindingFlags.NonPublic);
            if (nestedSpawner == null || !ReferenceEquals(nestedSpawner.Assembly, nativeAssembly) ||
                !ReferenceEquals(nestedSpawner.Module, nativeAssembly.ManifestModule) ||
                nestedSpawner.FullName != "MobSpawner+SerializableSpawner" ||
                nestedSpawner.IsGenericType || nestedSpawner.ContainsGenericParameters)
            {
                error = "native nested type identity does not match MobSpawner.SerializableSpawner";
                types.Clear();
                return false;
            }
            types.Add("MobSpawner+SerializableSpawner", nestedSpawner);

            Type tavern = types["PlayersTavernEngine"];
            Type nestedLock = tavern.GetNestedType("GDPointLock",
                BindingFlags.Public | BindingFlags.NonPublic);
            if (nestedLock == null || !ReferenceEquals(nestedLock.Assembly, nativeAssembly) ||
                !ReferenceEquals(nestedLock.Module, nativeAssembly.ManifestModule) ||
                nestedLock.FullName != "PlayersTavernEngine+GDPointLock" ||
                nestedLock.IsGenericType || nestedLock.ContainsGenericParameters)
            {
                error = "native nested type identity does not match PlayersTavernEngine.GDPointLock";
                types.Clear();
                return false;
            }
            types.Add("PlayersTavernEngine+GDPointLock", nestedLock);
            return true;
        }

        private static bool TryResolveTargets(Dictionary<string, Type> types,
            NativeBootstrapNativeConstructionMetadataSnapshot metadataSnapshot,
            out TargetRole[] targets, out string error)
        {
            return TryResolveTargetsCore(types, metadataSnapshot,
                TargetResolutionPolicy.StrictExecutableGraph, out targets, out error);
        }

        private static bool TryResolveH1BackingTargets(Dictionary<string, Type> types,
            NativeBootstrapNativeConstructionMetadataSnapshot metadataSnapshot,
            out TargetRole[] targets, out string error)
        {
            return TryResolveTargetsCore(types, metadataSnapshot,
                TargetResolutionPolicy.H1RawBacking, out targets, out error);
        }

        private static bool TryResolveTargetsCore(Dictionary<string, Type> types,
            NativeBootstrapNativeConstructionMetadataSnapshot metadataSnapshot,
            TargetResolutionPolicy policy, out TargetRole[] targets, out string error)
        {
            targets = null;
            error = "a native construction member has an unexpected signature or identity";
            Type item = types["Item"];
            Type smartExpression = types["SmartExpression"];
            Type gameRes = types["GameRes"];
            Type questSystem = types["QuestSystem"];
            Type achievementsSystem = types["AchievementsSystem"];
            Type serializableGameMap = types["SerializableGameMap"];
            Type craftsInventory = types["CraftsInventory"];
            Type savedDungeonsList = types["SavedDungeonsList"];
            Type savedWorkersList = types["SavedWorkersList"];
            Type playersTavernEngine = types["PlayersTavernEngine"];
            Type refugeeCampData = types["DLCRefugees.RefugeeCampData"];
            Type refugeeInfo = types["DLCRefugees.RefugeeInfo"];
            Type gameLogics = types["GameLogics"];
            Type knownNpcList = types["KnownNPCList"];
            Type lazyConsts = types["LazyConsts"];

            targets = new[]
            {
                new TargetRole("Item..ctor()", item, ".ctor", typeof(void), Type.EmptyTypes,
                    false, true),
                new TargetRole("Item..ctor(string,int)", item, ".ctor", typeof(void),
                    new[] { typeof(string), typeof(int) }, false, true),
                new TargetRole("Item.CheckAndInitBagItem()", item,
                    "CheckAndInitBagItem", typeof(bool), Type.EmptyTypes, false, false),
                new TargetRole("Item.set_durability(float)", item, "set_durability",
                    typeof(void), new[] { typeof(float) }, false, true),
                new TargetRole("SmartExpression..ctor()", smartExpression, ".ctor",
                    typeof(void), Type.EmptyTypes, false, true),
                new TargetRole("GameRes..ctor()", gameRes, ".ctor", typeof(void),
                    Type.EmptyTypes, false, true),
                new TargetRole("GameRes.set_durability(float)", gameRes, "set_durability",
                    typeof(void), new[] { typeof(float) }, false, true),
                new TargetRole("QuestSystem..ctor()", questSystem, ".ctor", typeof(void),
                    Type.EmptyTypes, false, true),
                new TargetRole("AchievementsSystem..ctor()", achievementsSystem, ".ctor",
                    typeof(void), Type.EmptyTypes, false, true),
                new TargetRole("SerializableGameMap..ctor()", serializableGameMap,
                    ".ctor", typeof(void), Type.EmptyTypes, false, true),
                new TargetRole("CraftsInventory..ctor()", craftsInventory, ".ctor",
                    typeof(void), Type.EmptyTypes, false, true),
                new TargetRole("SavedDungeonsList..ctor()", savedDungeonsList, ".ctor",
                    typeof(void), Type.EmptyTypes, false, true),
                new TargetRole("SavedWorkersList..ctor()", savedWorkersList, ".ctor",
                    typeof(void), Type.EmptyTypes, false, true),
                new TargetRole("PlayersTavernEngine..ctor()", playersTavernEngine,
                    ".ctor", typeof(void), Type.EmptyTypes, false, true),
                new TargetRole("DLCRefugees.RefugeeCampData..ctor()", refugeeCampData,
                    ".ctor", typeof(void), Type.EmptyTypes, false, true),
                new TargetRole("DLCRefugees.RefugeeInfo..ctor(string,string)", refugeeInfo,
                    ".ctor", typeof(void), new[] { typeof(string), typeof(string) }, false, true),
                new TargetRole("GameLogics..ctor()", gameLogics, ".ctor", typeof(void),
                    Type.EmptyTypes, false, true),
                new TargetRole("KnownNPCList..ctor()", knownNpcList, ".ctor",
                    typeof(void), Type.EmptyTypes, false, true),
                new TargetRole("LazyConsts.get_VERSION()", lazyConsts, "get_VERSION",
                    typeof(float), Type.EmptyTypes, true, true),
                new TargetRole("SmartExpression..cctor", smartExpression, ".cctor",
                    typeof(void), Type.EmptyTypes, true, false),
                new TargetRole("LazyConsts..cctor", lazyConsts, ".cctor", typeof(void),
                    Type.EmptyTypes, true, false),
            };

            for (int index = 0; index < targets.Length; index++)
            {
                TargetRole target = targets[index];
                MethodBase method;
                if (target.MemberName == ".ctor")
                {
                    method = target.DeclaringType.GetConstructor(DeclaredInstance, null,
                        target.ParameterTypes, null);
                }
                else if (target.MemberName == ".cctor")
                {
                    method = target.DeclaringType.TypeInitializer;
                }
                else
                {
                    BindingFlags flags = target.IsStatic ? DeclaredStatic : DeclaredInstance;
                    method = target.DeclaringType.GetMethod(target.MemberName, flags,
                        null, target.ParameterTypes, null);
                }

                if (method == null || method.DeclaringType != target.DeclaringType ||
                    !ReferenceEquals(method.DeclaringType.Assembly,
                        target.DeclaringType.Assembly) || method.IsStatic != target.IsStatic ||
                    method.IsGenericMethod || method.ContainsGenericParameters ||
                    method.CallingConvention != (CallingConventions.Standard |
                        (target.IsStatic ? (CallingConventions)0 : CallingConventions.HasThis)) ||
                    method.IsPublic != target.IsPublic ||
                    method.IsPrivate != !target.IsPublic ||
                    method.IsSpecialName != (target.MemberName == ".ctor" ||
                        target.MemberName == ".cctor" ||
                        target.MemberName.StartsWith("get_", StringComparison.Ordinal) ||
                        target.MemberName.StartsWith("set_", StringComparison.Ordinal)) ||
                    method.IsConstructor != (target.MemberName == ".ctor") ||
                    !(policy == TargetResolutionPolicy.StrictExecutableGraph
                        ? HasExpectedMethodAttributes(method, target)
                        : HasExpectedMethodMetadataAttributes(method, target)) ||
                    !SignatureMatches(method, target.ReturnType, target.ParameterTypes,
                        metadataSnapshot))
                {
                    error = target.Name + " signature or owner identity changed";
                    targets = null;
                    return false;
                }

                if (target.MemberName == ".cctor" &&
                    (!method.IsSpecialName || !method.IsPrivate || !method.IsStatic ||
                        method.IsPublic))
                {
                    error = target.Name + " type-initializer metadata changed";
                    targets = null;
                    return false;
                }
                target.Method = method;
            }
            error = null;
            return true;
        }

        private static bool SignatureMatches(MethodBase method, Type returnType,
            Type[] parameterTypes,
            NativeBootstrapNativeConstructionMetadataSnapshot metadataSnapshot)
        {
            MethodInfo methodInfo = method as MethodInfo;
            if (methodInfo == null)
            {
                if (!(method is ConstructorInfo) || returnType != typeof(void) ||
                    !TryNormalizeMethodReturnAttributes(method,
                        ParameterAttributes.None, metadataSnapshot, out _)) return false;
            }
            else if (methodInfo.ReturnType != returnType ||
                !TryNormalizeMethodReturnAttributes(methodInfo,
                    methodInfo.ReturnParameter.Attributes, metadataSnapshot, out _) ||
                methodInfo.ReturnParameter.GetRequiredCustomModifiers().Length != 0 ||
                methodInfo.ReturnParameter.GetOptionalCustomModifiers().Length != 0)
            {
                return false;
            }

            ParameterInfo[] parameters = method.GetParameters();
            if (parameters.Length != parameterTypes.Length) return false;
            for (int index = 0; index < parameters.Length; index++)
            {
                ParameterInfo parameter = parameters[index];
                if (parameter.ParameterType != parameterTypes[index] ||
                    parameter.IsOut || parameter.IsRetval ||
                    parameter.Attributes != ParameterAttributes.None ||
                    parameter.GetRequiredCustomModifiers().Length != 0 ||
                    parameter.GetOptionalCustomModifiers().Length != 0)
                    return false;
            }
            return true;
        }

        /// <summary>
        /// Mono exposes a synthetic Retval flag for some return parameters even
        /// when the exact admitted MethodDef carries no return flags. Normalize
        /// only that one discrepancy, after checking the bound snapshot's raw
        /// return metadata. Other flags, absent snapshots, or changed metadata
        /// remain refused.
        /// </summary>
        internal static bool TryNormalizeMethodReturnAttributes(MethodBase method,
            ParameterAttributes reflectedAttributes,
            NativeBootstrapNativeConstructionMetadataSnapshot metadataSnapshot,
            out ParameterAttributes normalizedAttributes)
        {
            normalizedAttributes = reflectedAttributes;
            if (!(method is MethodInfo))
            {
                if (reflectedAttributes != ParameterAttributes.None) return false;
                if (metadataSnapshot == null) return true;
                return metadataSnapshot.TryGetMethodReturnAttributes(method,
                        out int constructorReturnAttributes, out _) &&
                    constructorReturnAttributes == (int)ParameterAttributes.None;
            }

            if (metadataSnapshot == null)
                return reflectedAttributes == ParameterAttributes.None;

            if (!metadataSnapshot.TryGetMethodReturnAttributes(method,
                    out int metadataAttributes, out _) ||
                metadataAttributes != (int)ParameterAttributes.None)
                return false;
            if (reflectedAttributes != ParameterAttributes.None &&
                reflectedAttributes != ParameterAttributes.Retval)
                return false;
            normalizedAttributes = ParameterAttributes.None;
            return true;
        }

        private static bool TryNormalizeMethodImplementationFlags(MethodBase method,
            Assembly unityAssembly,
            NativeBootstrapNativeConstructionMetadataSnapshot metadataSnapshot,
            out MethodImplAttributes normalizedFlags)
        {
            normalizedFlags = method.GetMethodImplementationFlags();
            Type vector2 = unityAssembly == null ? null :
                unityAssembly.GetType("UnityEngine.Vector2", false);
            if (method.Name != ".ctor" || method.DeclaringType != vector2)
                return true;

            if (normalizedFlags == MethodImplAttributes.IL)
                return true;
            if (normalizedFlags != (MethodImplAttributes.IL |
                    MethodImplAttributes.AggressiveInlining) ||
                metadataSnapshot == null || !(method is ConstructorInfo constructor) ||
                !ReferenceEquals(constructor.Module, unityAssembly.ManifestModule) ||
                constructor.Attributes != (MethodAttributes.Public |
                    MethodAttributes.HideBySig | MethodAttributes.SpecialName |
                    MethodAttributes.RTSpecialName) ||
                constructor.CallingConvention != (CallingConventions.Standard |
                    CallingConventions.HasThis))
                return false;

            ParameterInfo[] parameters = constructor.GetParameters();
            if (parameters.Length != 2 || parameters[0].ParameterType != typeof(float) ||
                parameters[1].ParameterType != typeof(float) ||
                parameters[0].Attributes != ParameterAttributes.None ||
                parameters[1].Attributes != ParameterAttributes.None ||
                !metadataSnapshot.TryProveNoCustomModifiers(constructor, out _) ||
                !HasReviewedVector2ConstructorImplementation(constructor, unityAssembly))
                return false;

            // The validated installed variant differs only by this exact
            // AggressiveInlining bit. Canonicalize it to the longstanding IL
            // identity so the LazyConsts body profile remains stable.
            normalizedFlags = MethodImplAttributes.IL;
            return true;
        }

        private static bool HasExpectedMethodAttributes(MethodBase method,
            TargetRole target)
        {
            return HasExpectedMethodMetadataAttributes(method, target) &&
                method.GetMethodImplementationFlags() == MethodImplAttributes.IL;
        }

        private static bool HasExpectedMethodMetadataAttributes(MethodBase method,
            TargetRole target)
        {
            MethodAttributes expected;
            if (target.MemberName == ".ctor")
            {
                expected = MethodAttributes.Public | MethodAttributes.HideBySig |
                    MethodAttributes.SpecialName | MethodAttributes.RTSpecialName;
            }
            else if (target.MemberName == ".cctor")
            {
                expected = MethodAttributes.Private | MethodAttributes.Static |
                    MethodAttributes.HideBySig | MethodAttributes.SpecialName |
                    MethodAttributes.RTSpecialName;
            }
            else if (target.MemberName.StartsWith("get_", StringComparison.Ordinal))
            {
                expected = MethodAttributes.Public | MethodAttributes.Static |
                    MethodAttributes.HideBySig | MethodAttributes.SpecialName;
            }
            else if (target.MemberName.StartsWith("set_", StringComparison.Ordinal))
            {
                expected = MethodAttributes.Public | MethodAttributes.HideBySig |
                    MethodAttributes.SpecialName;
            }
            else
            {
                expected = MethodAttributes.Private | MethodAttributes.HideBySig;
            }
            return method.Attributes == expected;
        }

        private static bool TryValidateTypeInitializerSurface(
            Dictionary<string, Type> types, out Type[] typesWithoutInitializers,
            out MethodBase[] presentInitializers, out string error)
        {
            typesWithoutInitializers = null;
            presentInitializers = null;
            error = "native type-initializer surface changed";
            var absent = new Type[NativeTypeNamesWithoutInitializer.Length];
            for (int index = 0; index < NativeTypeNamesWithoutInitializer.Length; index++)
            {
                Type type = types[NativeTypeNamesWithoutInitializer[index]];
                if (type.TypeInitializer != null)
                {
                    error = NativeTypeNamesWithoutInitializer[index] +
                        " gained an unexpected type initializer";
                    return false;
                }
                absent[index] = type;
            }

            string[] expectedNames = { "SmartExpression", "LazyConsts" };
            var initializers = new MethodBase[expectedNames.Length];
            for (int index = 0; index < expectedNames.Length; index++)
            {
                Type type = types[expectedNames[index]];
                MethodBase initializer = type.TypeInitializer;
                if (initializer == null || initializer.DeclaringType != type ||
                    !ReferenceEquals(initializer.DeclaringType.Assembly, type.Assembly) ||
                    !initializer.IsStatic || !initializer.IsPrivate ||
                    !initializer.IsSpecialName || initializer.IsConstructor ||
                    initializer.IsGenericMethod || initializer.ContainsGenericParameters ||
                    initializer.GetParameters().Length != 0 ||
                    initializer.CallingConvention != CallingConventions.Standard ||
                    (type.Attributes & TypeAttributes.BeforeFieldInit) == 0)
                {
                    error = expectedNames[index] +
                        " does not have its exact retained beforefieldinit cctor";
                    return false;
                }
                initializers[index] = initializer;
            }

            typesWithoutInitializers = absent;
            presentInitializers = initializers;
            error = null;
            return true;
        }

        internal static bool TryComputeProfileHash(MethodBase method, Assembly nativeAssembly,
            Assembly unityAssembly, out string hash, out string error)
        {
            return TryComputeProfileHash(method, nativeAssembly, unityAssembly, null,
                out hash, out error);
        }

        internal static bool TryComputeProfileHash(MethodBase method, Assembly nativeAssembly,
            Assembly unityAssembly,
            NativeBootstrapNativeConstructionMetadataSnapshot metadataSnapshot,
            out string hash, out string error)
        {
            hash = null;
            error = "method body is missing or unsupported";
            if (!TryBuildCanonicalBody(method, nativeAssembly, unityAssembly,
                    metadataSnapshot, out string canonical, out error))
                return false;
            using (SHA256 algorithm = SHA256.Create())
            {
                byte[] digest = algorithm.ComputeHash(Encoding.UTF8.GetBytes(canonical));
                var builder = new StringBuilder(digest.Length * 2);
                for (int index = 0; index < digest.Length; index++)
                    builder.Append(digest[index].ToString("X2", CultureInfo.InvariantCulture));
                hash = builder.ToString();
            }
            error = null;
            return true;
        }

        // Test-only diagnostic access is intentionally non-authoritative. It is
        // used to freeze fixture profiles; production callers must use TryValidate.
        internal static bool TryDescribeBodyForFixture(MethodBase method,
            Assembly nativeAssembly, Assembly unityAssembly, out string description)
        {
            return TryBuildCanonicalBody(method, nativeAssembly, unityAssembly,
                null, out description, out _);
        }

        private static bool TryBuildCanonicalBody(MethodBase method,
            Assembly nativeAssembly, Assembly unityAssembly,
            NativeBootstrapNativeConstructionMetadataSnapshot metadataSnapshot,
            out string canonical, out string error)
        {
            canonical = null;
            error = "method body is missing or unsupported";
            if (method == null || method.DeclaringType == null || method.IsAbstract ||
                method.ContainsGenericParameters)
                return false;

            MethodBody body;
            byte[] bytes;
            try
            {
                body = method.GetMethodBody();
                bytes = body == null ? null : body.GetILAsByteArray();
            }
            catch (Exception)
            {
                return false;
            }
            if (body == null || bytes == null || bytes.Length == 0)
                return false;

            if (!TryDecodeInstructions(method, bytes, nativeAssembly, unityAssembly,
                    metadataSnapshot,
                    out List<DecodedInstruction> instructions))
            {
                error = "method body IL could not be decoded without an unsupported operand";
                return false;
            }

            var offsets = new Dictionary<int, int>();
            for (int index = 0; index < instructions.Count; index++)
                offsets.Add(instructions[index].Offset, index);
            offsets.Add(bytes.Length, instructions.Count);
            var builder = new StringBuilder();
            builder.Append("maxstack=").Append(body.MaxStackSize.ToString(CultureInfo.InvariantCulture));
            builder.Append(";initlocals=").Append(body.InitLocals ? "1" : "0");
            if (method.IsGenericMethod)
            {
                builder.Append(";methodargs=");
                Type[] methodArguments = method.GetGenericArguments();
                for (int index = 0; index < methodArguments.Length; index++)
                {
                    if (index != 0) builder.Append(',');
                    builder.Append(TypeIdentity(methodArguments[index], nativeAssembly,
                        unityAssembly));
                }
            }
            builder.Append(";locals=");
            for (int index = 0; index < body.LocalVariables.Count; index++)
            {
                LocalVariableInfo local = body.LocalVariables[index];
                if (index != 0) builder.Append(',');
                builder.Append(index.ToString(CultureInfo.InvariantCulture)).Append(':')
                    .Append(TypeIdentity(local.LocalType, nativeAssembly, unityAssembly))
                    .Append(':').Append(local.IsPinned ? '1' : '0');
            }
            if (body.ExceptionHandlingClauses.Count != 0)
            {
                builder.Append(";ehcount=").Append(body.ExceptionHandlingClauses.Count
                    .ToString(CultureInfo.InvariantCulture));
                for (int index = 0; index < body.ExceptionHandlingClauses.Count; index++)
                {
                    ExceptionHandlingClause clause = body.ExceptionHandlingClauses[index];
                    if (!offsets.TryGetValue(clause.TryOffset, out int tryStart) ||
                        !offsets.TryGetValue(clause.TryOffset + clause.TryLength,
                            out int tryEnd) ||
                        !offsets.TryGetValue(clause.HandlerOffset, out int handlerStart) ||
                        !offsets.TryGetValue(clause.HandlerOffset + clause.HandlerLength,
                            out int handlerEnd))
                    {
                        error = "method body exception region is not on instruction boundaries";
                        return false;
                    }
                    builder.Append("\neh:").Append(index.ToString(CultureInfo.InvariantCulture))
                        .Append('|').Append(((int)clause.Flags).ToString(
                            CultureInfo.InvariantCulture))
                        .Append('|').Append(tryStart.ToString(CultureInfo.InvariantCulture))
                        .Append(':').Append(tryEnd.ToString(CultureInfo.InvariantCulture))
                        .Append('|').Append(handlerStart.ToString(CultureInfo.InvariantCulture))
                        .Append(':').Append(handlerEnd.ToString(CultureInfo.InvariantCulture))
                        .Append('|');
                    if (clause.Flags == ExceptionHandlingClauseOptions.Filter)
                    {
                        if (!offsets.TryGetValue(clause.FilterOffset, out int filterStart))
                        {
                            error = "method body filter is not on an instruction boundary";
                            return false;
                        }
                        builder.Append(filterStart.ToString(CultureInfo.InvariantCulture));
                    }
                    else builder.Append("none");
                    Type catchType = clause.Flags == ExceptionHandlingClauseOptions.Clause ?
                        clause.CatchType : null;
                    builder.Append('|').Append(catchType == null ? "none" :
                        TypeIdentity(catchType, nativeAssembly, unityAssembly));
                }
            }
            for (int index = 0; index < instructions.Count; index++)
            {
                DecodedInstruction instruction = instructions[index];
                builder.Append('\n').Append(index.ToString(CultureInfo.InvariantCulture))
                    .Append(':').Append(instruction.Code.Name);
                if (instruction.Operand != null)
                    builder.Append(':').Append(instruction.Operand);
                if (instruction.BranchTargetOffsets != null)
                {
                    builder.Append("->");
                    for (int targetIndex = 0;
                        targetIndex < instruction.BranchTargetOffsets.Length; targetIndex++)
                    {
                        if (targetIndex != 0) builder.Append(',');
                        if (!offsets.TryGetValue(instruction.BranchTargetOffsets[targetIndex],
                                out int target))
                        {
                            error = "method body branch target is not an instruction boundary";
                            return false;
                        }
                        builder.Append(target.ToString(CultureInfo.InvariantCulture));
                    }
                }
            }
            canonical = builder.ToString();
            error = null;
            return true;
        }

        private static bool TryDecodeInstructions(MethodBase method, byte[] bytes,
            Assembly nativeAssembly, Assembly unityAssembly,
            NativeBootstrapNativeConstructionMetadataSnapshot metadataSnapshot,
            out List<DecodedInstruction> instructions)
        {
            instructions = new List<DecodedInstruction>();
            int offset = 0;
            Type[] typeArguments = method.DeclaringType.GetGenericArguments();
            Type[] methodArguments = method.IsGenericMethod ?
                method.GetGenericArguments() : Type.EmptyTypes;
            while (offset < bytes.Length)
            {
                int instructionOffset = offset;
                short value = bytes[offset++];
                if (value == 0xFE)
                {
                    if (offset >= bytes.Length) return false;
                    value = (short)(0xFE00 | bytes[offset++]);
                }
                if (!OpCodesByValue.TryGetValue(value, out OpCode opcode)) return false;
                var instruction = new DecodedInstruction
                {
                    Offset = instructionOffset,
                    Code = opcode,
                };
                object branchOffsets = null;
                switch (opcode.OperandType)
                {
                    case OperandType.InlineNone:
                        instruction.Operand = InlineNoneOperand(opcode);
                        break;
                    case OperandType.ShortInlineI:
                        if (offset >= bytes.Length) return false;
                        instruction.Operand = unchecked((sbyte)bytes[offset++])
                            .ToString(CultureInfo.InvariantCulture);
                        break;
                    case OperandType.InlineI:
                        if (offset + sizeof(int) > bytes.Length) return false;
                        instruction.Operand = BitConverter.ToInt32(bytes, offset)
                            .ToString(CultureInfo.InvariantCulture);
                        offset += sizeof(int);
                        break;
                    case OperandType.InlineI8:
                        if (offset + sizeof(long) > bytes.Length) return false;
                        instruction.Operand = BitConverter.ToInt64(bytes, offset)
                            .ToString(CultureInfo.InvariantCulture);
                        offset += sizeof(long);
                        break;
                    case OperandType.ShortInlineR:
                        if (offset + sizeof(float) > bytes.Length) return false;
                        instruction.Operand = BitConverter.ToInt32(bytes, offset)
                            .ToString("X8", CultureInfo.InvariantCulture);
                        offset += sizeof(float);
                        break;
                    case OperandType.InlineR:
                        if (offset + sizeof(double) > bytes.Length) return false;
                        instruction.Operand = BitConverter.ToInt64(bytes, offset)
                            .ToString("X16", CultureInfo.InvariantCulture);
                        offset += sizeof(double);
                        break;
                    case OperandType.ShortInlineVar:
                        if (offset >= bytes.Length) return false;
                        instruction.Operand = "var:" + bytes[offset++]
                            .ToString(CultureInfo.InvariantCulture);
                        break;
                    case OperandType.InlineVar:
                        if (offset + sizeof(ushort) > bytes.Length) return false;
                        instruction.Operand = "var:" + BitConverter.ToUInt16(bytes, offset)
                            .ToString(CultureInfo.InvariantCulture);
                        offset += sizeof(ushort);
                        break;
                    case OperandType.ShortInlineBrTarget:
                        if (offset >= bytes.Length) return false;
                        sbyte shortDelta = unchecked((sbyte)bytes[offset++]);
                        branchOffsets = new[] { offset + shortDelta };
                        break;
                    case OperandType.InlineBrTarget:
                        if (offset + sizeof(int) > bytes.Length) return false;
                        int longDelta = BitConverter.ToInt32(bytes, offset);
                        offset += sizeof(int);
                        branchOffsets = new[] { offset + longDelta };
                        break;
                    case OperandType.InlineSwitch:
                        if (offset + sizeof(int) > bytes.Length) return false;
                        int count = BitConverter.ToInt32(bytes, offset);
                        if (count < 0 || count >
                            (bytes.Length - offset - sizeof(int)) / sizeof(int))
                            return false;
                        offset += sizeof(int);
                        int tableEnd = offset + count * sizeof(int);
                        var targets = new int[count];
                        for (int targetIndex = 0; targetIndex < count; targetIndex++)
                        {
                            int delta = BitConverter.ToInt32(bytes, offset);
                            offset += sizeof(int);
                            targets[targetIndex] = tableEnd + delta;
                        }
                        branchOffsets = targets;
                        instruction.Operand = "count:" + count.ToString(CultureInfo.InvariantCulture);
                        break;
                    case OperandType.InlineString:
                        if (!TryReadToken(bytes, ref offset, out int stringToken)) return false;
                        try
                        {
                            string literal = method.Module.ResolveString(stringToken);
                            instruction.Operand = "str:" + Convert.ToBase64String(
                                Encoding.UTF8.GetBytes(literal));
                        }
                        catch (Exception)
                        {
                            return false;
                        }
                        break;
                    case OperandType.InlineMethod:
                    case OperandType.InlineField:
                    case OperandType.InlineTok:
                    case OperandType.InlineType:
                        if (!TryReadToken(bytes, ref offset, out int token)) return false;
                        try
                        {
                            MemberInfo member = opcode.OperandType == OperandType.InlineType
                                ? (MemberInfo)method.Module.ResolveType(token, typeArguments,
                                    methodArguments)
                                : method.Module.ResolveMember(token, typeArguments,
                                    methodArguments);
                            if (member == null || !TryMemberIdentity(member, nativeAssembly,
                                    unityAssembly, metadataSnapshot,
                                    out instruction.Operand)) return false;
                        }
                        catch (Exception)
                        {
                            return false;
                        }
                        break;
                    default:
                        return false;
                }
                instruction.EndOffset = offset;
                instruction.BranchTargetOffsets = branchOffsets as int[];
                instructions.Add(instruction);
            }
            return offset == bytes.Length && instructions.Count > 0;
        }

        private static bool TryMemberIdentity(MemberInfo member, Assembly nativeAssembly,
            Assembly unityAssembly,
            NativeBootstrapNativeConstructionMetadataSnapshot metadataSnapshot,
            out string identity)
        {
            identity = null;
            if (member is Type type)
            {
                identity = "type:" + TypeIdentity(type, nativeAssembly, unityAssembly);
                return true;
            }
            if (member is MethodBase method)
            {
                if (method.DeclaringType == null ||
                    !HasNoMethodCustomModifiers(method, metadataSnapshot))
                    return false;
                ParameterAttributes reflectedReturnAttributes = method is MethodInfo methodWithReturn ?
                    methodWithReturn.ReturnParameter.Attributes : ParameterAttributes.None;
                if (!TryNormalizeMethodReturnAttributes(method,
                        reflectedReturnAttributes, metadataSnapshot,
                        out ParameterAttributes returnAttributes))
                    return false;
                if (!TryNormalizeMethodImplementationFlags(method, unityAssembly,
                        metadataSnapshot, out MethodImplAttributes implementationFlags))
                    return false;
                var builder = new StringBuilder();
                builder.Append("method:")
                    .Append(TypeIdentity(method.DeclaringType, nativeAssembly, unityAssembly))
                    .Append("::").Append(method.Name)
                    .Append("|static=").Append(method.IsStatic ? '1' : '0')
                    .Append("|public=").Append(method.IsPublic ? '1' : '0')
                    .Append("|private=").Append(method.IsPrivate ? '1' : '0')
                    .Append("|special=").Append(method.IsSpecialName ? '1' : '0')
                    .Append("|rtspecial=").Append(method.IsConstructor ? '1' : '0')
                    .Append("|attrs=").Append(((int)method.Attributes)
                        .ToString(CultureInfo.InvariantCulture))
                    .Append("|impl=").Append(((int)implementationFlags)
                        .ToString(CultureInfo.InvariantCulture))
                    .Append("|cc=").Append(((int)method.CallingConvention)
                        .ToString(CultureInfo.InvariantCulture))
                    .Append("|generic=").Append(method.IsGenericMethod ?
                        method.GetGenericArguments().Length.ToString(CultureInfo.InvariantCulture) : "0")
                    .Append("|return=")
                    .Append(method is MethodInfo methodInfo ?
                        TypeIdentity(methodInfo.ReturnType, nativeAssembly, unityAssembly) :
                        TypeIdentity(typeof(void), nativeAssembly, unityAssembly))
                    .Append("|return-attrs=").Append(((int)returnAttributes)
                        .ToString(CultureInfo.InvariantCulture))
                    .Append("|params=");
                ParameterInfo[] parameters = method.GetParameters();
                for (int index = 0; index < parameters.Length; index++)
                {
                    if (index != 0) builder.Append(',');
                    builder.Append(TypeIdentity(parameters[index].ParameterType,
                        nativeAssembly, unityAssembly));
                    builder.Append("[attrs=").Append(((int)parameters[index].Attributes)
                        .ToString(CultureInfo.InvariantCulture));
                    Type[] required = parameters[index].GetRequiredCustomModifiers();
                    Type[] optional = parameters[index].GetOptionalCustomModifiers();
                    builder.Append(";req=").Append(JoinTypeIdentities(required,
                        nativeAssembly, unityAssembly)).Append(";opt=")
                        .Append(JoinTypeIdentities(optional, nativeAssembly, unityAssembly))
                        .Append(']');
                }
                identity = builder.ToString();
                return true;
            }
            if (member is FieldInfo field)
            {
                if (field.DeclaringType == null ||
                    !HasNoFieldCustomModifiers(field, metadataSnapshot))
                    return false;
                identity = "field:" + TypeIdentity(field.DeclaringType, nativeAssembly,
                    unityAssembly) + "::" + field.Name + ":" +
                    TypeIdentity(field.FieldType, nativeAssembly, unityAssembly) +
                    "|static=" + (field.IsStatic ? "1" : "0") +
                    "|initonly=" + (field.IsInitOnly ? "1" : "0") +
                    "|literal=" + (field.IsLiteral ? "1" : "0") +
                    "|attrs=" + ((int)field.Attributes).ToString(CultureInfo.InvariantCulture) +
                    "|public=" + (field.IsPublic ? "1" : "0") +
                    "|private=" + (field.IsPrivate ? "1" : "0");
                return true;
            }
            return false;
        }

        private static bool HasNoMethodCustomModifiers(MethodBase method,
            NativeBootstrapNativeConstructionMetadataSnapshot metadataSnapshot)
        {
            ParameterInfo[] parameters = method.GetParameters();
            for (int index = 0; index < parameters.Length; index++)
            {
                if (parameters[index].GetRequiredCustomModifiers().Length != 0 ||
                    parameters[index].GetOptionalCustomModifiers().Length != 0)
                    return false;
            }

            MethodInfo methodInfo = method as MethodInfo;
            if (methodInfo != null &&
                (methodInfo.ReturnParameter.GetRequiredCustomModifiers().Length != 0 ||
                 methodInfo.ReturnParameter.GetOptionalCustomModifiers().Length != 0))
                return false;

            try
            {
                byte[] signature = method.Module.ResolveSignature(method.MetadataToken);
                int offset = 0;
                bool containsModifier;
                return TryReadMethodSignature(signature, ref offset, out containsModifier) &&
                    !containsModifier && offset == signature.Length;
            }
            catch (ArgumentOutOfRangeException)
            {
                // Mono rejects ResolveSignature for this valid MethodDef token.
                // Use only the exact MethodDef in the explicitly supplied
                // already-admitted snapshot; the portable/test-only path has no
                // snapshot and therefore remains fail-closed.
                return metadataSnapshot != null &&
                    metadataSnapshot.TryProveNoCustomModifiers(method, out _);
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool HasNoFieldCustomModifiers(FieldInfo field,
            NativeBootstrapNativeConstructionMetadataSnapshot metadataSnapshot)
        {
            if (field.GetRequiredCustomModifiers().Length != 0 ||
                field.GetOptionalCustomModifiers().Length != 0)
                return false;
            try
            {
                byte[] signature = field.Module.ResolveSignature(field.MetadataToken);
                int offset = 0;
                if (signature.Length == 0 || signature[offset++] != 0x06) return false;
                bool containsModifier;
                return TryReadSignatureType(signature, ref offset, out containsModifier) &&
                    !containsModifier && offset == signature.Length;
            }
            catch (ArgumentOutOfRangeException)
            {
                return metadataSnapshot != null &&
                    metadataSnapshot.TryProveNoCustomModifiers(field, out _);
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool TryReadMethodSignature(byte[] signature, ref int offset,
            out bool containsModifier)
        {
            containsModifier = false;
            if (signature == null || offset >= signature.Length) return false;
            byte callingConvention = signature[offset++];
            if ((callingConvention & 0x10) != 0 && !TrySkipCompressedInteger(signature,
                    ref offset))
                return false;
            if (!TryReadCompressedInteger(signature, ref offset, out int parameterCount) ||
                parameterCount < 0 ||
                !TryReadSignatureType(signature, ref offset, out bool returnModifier))
                return false;
            containsModifier = returnModifier;
            for (int index = 0; index < parameterCount; index++)
            {
                if (offset < signature.Length && signature[offset] == 0x41) offset++;
                if (!TryReadSignatureType(signature, ref offset, out bool parameterModifier))
                    return false;
                containsModifier |= parameterModifier;
            }
            return true;
        }

        private static bool TryReadSignatureType(byte[] signature, ref int offset,
            out bool containsModifier)
        {
            containsModifier = false;
            if (signature == null || offset >= signature.Length) return false;
            while (offset < signature.Length &&
                (signature[offset] == 0x1f || signature[offset] == 0x20))
            {
                containsModifier = true;
                offset++;
                if (!TrySkipCompressedInteger(signature, ref offset)) return false;
            }
            if (offset >= signature.Length) return false;
            byte elementType = signature[offset++];
            bool nestedModifier = false;
            switch (elementType)
            {
                case 0x01: // void
                case 0x02: // bool
                case 0x03: // char
                case 0x04: // int8
                case 0x05: // uint8
                case 0x06: // int16
                case 0x07: // uint16
                case 0x08: // int32
                case 0x09: // uint32
                case 0x0a: // int64
                case 0x0b: // uint64
                case 0x0c: // float32
                case 0x0d: // float64
                case 0x0e: // string
                case 0x16: // typed reference
                case 0x18: // native int
                case 0x19: // native uint
                case 0x1c: // object
                    return true;
                case 0x0f: // pointer
                case 0x10: // byref
                case 0x1d: // single-dimensional array
                    if (!TryReadSignatureType(signature, ref offset, out nestedModifier))
                        return false;
                    containsModifier |= nestedModifier;
                    return true;
                case 0x11: // value type
                case 0x12: // class
                case 0x13: // type generic parameter
                case 0x1e: // method generic parameter
                    return TrySkipCompressedInteger(signature, ref offset);
                case 0x14: // multidimensional array
                    if (!TryReadSignatureType(signature, ref offset, out nestedModifier))
                        return false;
                    containsModifier |= nestedModifier;
                    if (!TrySkipCompressedInteger(signature, ref offset) ||
                        !TryReadCompressedInteger(signature, ref offset, out int sizes) ||
                        sizes < 0)
                        return false;
                    for (int index = 0; index < sizes; index++)
                        if (!TrySkipCompressedInteger(signature, ref offset)) return false;
                    if (!TryReadCompressedInteger(signature, ref offset, out int lowerBounds) ||
                        lowerBounds < 0)
                        return false;
                    for (int index = 0; index < lowerBounds; index++)
                        if (!TrySkipCompressedInteger(signature, ref offset)) return false;
                    return true;
                case 0x15: // generic instantiation
                    if (offset >= signature.Length) return false;
                    byte genericTypeKind = signature[offset++];
                    if ((genericTypeKind != 0x11 && genericTypeKind != 0x12) ||
                        !TrySkipCompressedInteger(signature, ref offset) ||
                        !TryReadCompressedInteger(signature, ref offset, out int arguments) ||
                        arguments < 0)
                        return false;
                    for (int index = 0; index < arguments; index++)
                    {
                        if (!TryReadSignatureType(signature, ref offset,
                                out nestedModifier))
                            return false;
                        containsModifier |= nestedModifier;
                    }
                    return true;
                case 0x1b: // function pointer
                    if (!TryReadMethodSignature(signature, ref offset,
                            out nestedModifier))
                        return false;
                    containsModifier |= nestedModifier;
                    return true;
                default:
                    return false;
            }
        }

        private static bool TryReadCompressedInteger(byte[] signature, ref int offset,
            out int value)
        {
            value = 0;
            if (offset >= signature.Length) return false;
            byte first = signature[offset++];
            if ((first & 0x80) == 0)
            {
                value = first;
                return true;
            }
            if ((first & 0xc0) == 0x80)
            {
                if (offset >= signature.Length) return false;
                value = ((first & 0x3f) << 8) | signature[offset++];
                return true;
            }
            if ((first & 0xe0) == 0xc0)
            {
                if (offset + 3 > signature.Length) return false;
                value = ((first & 0x1f) << 24) | (signature[offset] << 16) |
                    (signature[offset + 1] << 8) | signature[offset + 2];
                offset += 3;
                return true;
            }
            return false;
        }

        private static bool TrySkipCompressedInteger(byte[] signature, ref int offset)
        {
            return TryReadCompressedInteger(signature, ref offset, out int ignored);
        }

        private static string JoinTypeIdentities(Type[] types, Assembly nativeAssembly,
            Assembly unityAssembly)
        {
            var builder = new StringBuilder();
            for (int index = 0; index < types.Length; index++)
            {
                if (index != 0) builder.Append(',');
                builder.Append(TypeIdentity(types[index], nativeAssembly, unityAssembly));
            }
            return builder.ToString();
        }

        private static string TypeIdentity(Type type, Assembly nativeAssembly,
            Assembly unityAssembly)
        {
            if (type.IsByRef) return "byref(" + TypeIdentity(type.GetElementType(),
                nativeAssembly, unityAssembly) + ")";
            if (type.IsPointer) return "ptr(" + TypeIdentity(type.GetElementType(),
                nativeAssembly, unityAssembly) + ")";
            if (type.IsArray) return "array" + type.GetArrayRank().ToString(
                CultureInfo.InvariantCulture) + "(" + TypeIdentity(type.GetElementType(),
                nativeAssembly, unityAssembly) + ")";
            if (type.IsGenericParameter)
                return "generic-param:" + type.GenericParameterPosition.ToString(
                    CultureInfo.InvariantCulture) + ":" + type.Name;

            Assembly owner = type.Assembly;
            string role = ReferenceEquals(owner, nativeAssembly) ? "native" :
                ReferenceEquals(owner, unityAssembly) ? "unity" :
                ReferenceEquals(owner, typeof(object).Assembly) ? "core" :
                "external(" + owner.FullName + ")";
            string typeName = type.IsGenericType ?
                type.GetGenericTypeDefinition().FullName : type.FullName;
            string name = role + ":" + typeName;
            if (!type.IsGenericType) return name;
            Type[] arguments = type.GetGenericArguments();
            var builder = new StringBuilder(name).Append('<');
            for (int index = 0; index < arguments.Length; index++)
            {
                if (index != 0) builder.Append(',');
                builder.Append(TypeIdentity(arguments[index], nativeAssembly, unityAssembly));
            }
            return builder.Append('>').ToString();
        }

        private static bool TryReadToken(byte[] bytes, ref int offset, out int token)
        {
            token = 0;
            if (offset + sizeof(int) > bytes.Length) return false;
            token = BitConverter.ToInt32(bytes, offset);
            offset += sizeof(int);
            return true;
        }

        private static string InlineNoneOperand(OpCode opcode)
        {
            if (opcode == OpCodes.Ldarg_0) return "arg:0";
            if (opcode == OpCodes.Ldarg_1) return "arg:1";
            if (opcode == OpCodes.Ldarg_2) return "arg:2";
            if (opcode == OpCodes.Ldarg_3) return "arg:3";
            if (opcode == OpCodes.Ldloc_0) return "local:0";
            if (opcode == OpCodes.Ldloc_1) return "local:1";
            if (opcode == OpCodes.Ldloc_2) return "local:2";
            if (opcode == OpCodes.Ldloc_3) return "local:3";
            if (opcode == OpCodes.Stloc_0) return "local:0";
            if (opcode == OpCodes.Stloc_1) return "local:1";
            if (opcode == OpCodes.Stloc_2) return "local:2";
            if (opcode == OpCodes.Stloc_3) return "local:3";
            return null;
        }

        private static Dictionary<short, OpCode> CreateOpCodeMap()
        {
            var result = new Dictionary<short, OpCode>();
            FieldInfo[] fields = typeof(OpCodes).GetFields(BindingFlags.Public |
                BindingFlags.Static);
            for (int index = 0; index < fields.Length; index++)
            {
                if (fields[index].FieldType != typeof(OpCode)) continue;
                OpCode opcode = (OpCode)fields[index].GetValue(null);
                result[opcode.Value] = opcode;
            }
            return result;
        }
    }
}
