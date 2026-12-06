using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Immutable backing-image and runtime MethodBase identity evidence for
    /// H1's fixed SmartSerializer/Unity closure. This is backing and identity
    /// evidence only: it does not admit an active patch graph, a constructed
    /// generic use, a fixture, serializer bytes, or any native execution.
    /// </summary>
    internal sealed class NativeBootstrapH1SerializerClosureReceipt
    {
        private readonly NativeBootstrapNativeConstructionImageAdmissionReceipt
            nativeBackingImages;
        private readonly NativeBootstrapH1SerializerClosureAdmission.ImageCustody
            firstPassImage;
        private readonly NativeBootstrapH1SerializerClosureAdmission.ImageCustody
            unityImage;
        private readonly ReadOnlyCollection<MethodBase> firstPassMethods;
        private readonly ReadOnlyCollection<MethodBase> unityMethods;
        private readonly int[] firstPassTokens;
        private readonly int[] unityTokens;

        internal IReadOnlyList<MethodBase> FirstPassMethods => firstPassMethods;
        internal IReadOnlyList<MethodBase> UnityMethods => unityMethods;

        internal bool ContainsNativeAssembly(Assembly assembly)
        {
            return nativeBackingImages != null &&
                nativeBackingImages.ContainsAssembly(assembly);
        }

        /// <summary>
        /// Cheap custody check used to bind one H1 admission to the exact
        /// backing receipt that the full pinned-graph validator will inspect.
        /// This does not replace <see cref="IsCurrent"/>.
        /// </summary>
        internal bool HasExactNativeBackingImages(
            NativeBootstrapNativeConstructionImageAdmissionReceipt receipt)
        {
            return receipt != null && ReferenceEquals(nativeBackingImages, receipt);
        }

        internal NativeBootstrapH1SerializerClosureReceipt(
            NativeBootstrapNativeConstructionImageAdmissionReceipt backingImages,
            NativeBootstrapH1SerializerClosureAdmission.ImageCustody firstPass,
            NativeBootstrapH1SerializerClosureAdmission.ImageCustody unity,
            MethodBase[] firstPassTargets, MethodBase[] unityTargets,
            int[] firstPassMethodTokens, int[] unityMethodTokens)
        {
            nativeBackingImages = backingImages ?? throw new ArgumentNullException(
                nameof(backingImages));
            firstPassImage = firstPass ?? throw new ArgumentNullException(
                nameof(firstPass));
            unityImage = unity ?? throw new ArgumentNullException(nameof(unity));
            firstPassMethods = new ReadOnlyCollection<MethodBase>(
                (MethodBase[])(firstPassTargets ?? throw new ArgumentNullException(
                    nameof(firstPassTargets))).Clone());
            unityMethods = new ReadOnlyCollection<MethodBase>(
                (MethodBase[])(unityTargets ?? throw new ArgumentNullException(
                    nameof(unityTargets))).Clone());
            firstPassTokens = (int[])(firstPassMethodTokens ??
                throw new ArgumentNullException(nameof(firstPassMethodTokens))).Clone();
            unityTokens = (int[])(unityMethodTokens ??
                throw new ArgumentNullException(nameof(unityMethodTokens))).Clone();
        }

        internal bool IsCurrent(out string error)
        {
            if (firstPassMethods.Count != 26 || unityMethods.Count != 12)
            {
                error = "the retained serializer closure method set is incomplete";
                return false;
            }
            if (!nativeBackingImages.IsBackingContentCurrent(out error)) return false;
            if (!firstPassImage.IsCurrent(out error) ||
                !unityImage.IsCurrent(out error))
                return false;

            if (!AreMethodIdentitiesCurrent(firstPassMethods,
                    firstPassTokens, firstPassImage.Assembly, out error) ||
                !AreMethodIdentitiesCurrent(unityMethods,
                    unityTokens, unityImage.Assembly, out error))
                return false;

            error = string.Empty;
            return true;
        }

        // Runtime identity is used only inside the owner-bound synchronous
        // native map-capture interval. Full public/currentness checks continue
        // to verify the backing bytes through IsCurrent.
        internal bool IsRuntimeIdentityCurrent(out string error)
        {
            return IsRuntimeIdentityCurrent(
                AppDomain.CurrentDomain.GetAssemblies(), out error);
        }

        internal bool IsRuntimeIdentityCurrent(Assembly[] loadedAssemblies,
            out string error)
        {
#if NATIVE_BOOTSTRAP_H1_INTEGRATION_TEST
            NativeBootstrapH1SerializerClosureAdmission
                .IncrementRuntimeIdentityValidationsForTest();
#endif
            if (firstPassMethods.Count != 26 || unityMethods.Count != 12)
            {
                error = "the retained serializer closure method set is incomplete";
                return false;
            }
            if (!nativeBackingImages.IsLoadedIdentitySetCurrent(
                    loadedAssemblies, out error) ||
                !firstPassImage.IsUniqueLoadedIdentityCurrent(loadedAssemblies,
                    out error) ||
                !unityImage.IsUniqueLoadedIdentityCurrent(loadedAssemblies,
                    out error))
                return false;
            if (!AreMethodIdentitiesCurrent(firstPassMethods,
                    firstPassTokens, firstPassImage.Assembly, out error) ||
                !AreMethodIdentitiesCurrent(unityMethods,
                    unityTokens, unityImage.Assembly, out error))
                return false;
            error = string.Empty;
            return true;
        }

        private static bool AreMethodIdentitiesCurrent(
            IReadOnlyList<MethodBase> methods, int[] tokens, Assembly assembly,
            out string error)
        {
            error = "an admitted serializer closure method identity changed";
            if (methods == null || tokens == null || assembly == null ||
                methods.Count == 0 || methods.Count != tokens.Length) return false;
            Module module;
            try { module = assembly.ManifestModule; }
            catch (Exception) { return false; }

            for (int index = 0; index < methods.Count; index++)
            {
                MethodBase method = methods[index];
                if (method == null) return false;
                try
                {
                    if (!ReferenceEquals(method.Module, module) ||
                        !ReferenceEquals(method.DeclaringType.Assembly, assembly) ||
                        method.MetadataToken != tokens[index])
                        return false;
                }
                catch (Exception) { return false; }
            }

            error = null;
            return true;
        }
    }

    /// <summary>
    /// Admits the exact installed backing images and runtime identities for
    /// H1's fixed serializer closure without invoking serializer, Unity, or
    /// native constructors. The firstpass assembly is selected only from the
    /// already-loaded assembly set; this helper never resolves or loads it.
    /// </summary>
    internal static class NativeBootstrapH1SerializerClosureAdmission
    {
        private const string FirstPassSimpleName = "Assembly-CSharp-firstpass";
        private const string FirstPassFileName = "Assembly-CSharp-firstpass.dll";
        private const string UnitySimpleName = "UnityEngine.CoreModule";
        private const string UnityFileName = "UnityEngine.CoreModule.dll";
        private const int MaximumImageLength = 268435456;
        private static readonly string[] NoParameters = new string[0];
#if NATIVE_BOOTSTRAP_H1_INTEGRATION_TEST
        private static int runtimeIdentityValidationsForTest;
        internal static int RuntimeIdentityValidationsForTest =>
            Volatile.Read(ref runtimeIdentityValidationsForTest);
        internal static void ResetRuntimeIdentityValidationsForTest() =>
            Interlocked.Exchange(ref runtimeIdentityValidationsForTest, 0);
        internal static void IncrementRuntimeIdentityValidationsForTest() =>
            Interlocked.Increment(ref runtimeIdentityValidationsForTest);
#endif

        private sealed class MethodSpec
        {
            internal readonly int Token;
            internal readonly string DeclaringType;
            internal readonly string Name;
            internal readonly string ReturnType;
            internal readonly string[] ParameterTypes;
            internal readonly int GenericArity;
            internal readonly GenericConstraint GenericConstraint;
            internal readonly bool IsStatic;

            internal MethodSpec(int token, string declaringType, string name,
                string returnType, string[] parameterTypes, int genericArity,
                GenericConstraint genericConstraint, bool isStatic)
            {
                Token = token;
                DeclaringType = declaringType;
                Name = name;
                ReturnType = returnType;
                ParameterTypes = parameterTypes;
                GenericArity = genericArity;
                GenericConstraint = genericConstraint;
                IsStatic = isStatic;
            }
        }

        private enum GenericConstraint
        {
            None,
            ReferenceType,
            DefaultConstructor,
        }

        /// <summary>
        /// Typed custody for one exact runtime assembly and its file-backed
        /// bytes. This deliberately does not use Assembly.Load, LoadFrom, or
        /// an assembly resolver.
        /// </summary>
        internal sealed class ImageCustody
        {
            internal Assembly Assembly { get; }
            internal string ImagePath => fullPath;
            internal Guid ModuleVersionId => moduleVersionId;

            private readonly string assemblyIdentity;
            private readonly string fullPath;
            private readonly Guid moduleVersionId;
            private readonly long length;
            private readonly DateTime lastWriteUtc;
            private readonly byte[] contentHash;
            private readonly NativeBootstrapBackingContentSnapshot backingContent;
            private readonly string expectedHash;
            private readonly long expectedLength;
            private readonly Guid expectedMvid;
            private readonly string expectedSimpleName;
            private readonly string expectedFileName;

            private ImageCustody(Assembly assembly, string identity, string path,
                Guid mvid, long imageLength, DateTime writeUtc, byte[] hash,
                NativeBootstrapBackingContentSnapshot capturedContent,
                string expectedSimple, string expectedFile, Guid expectedModule,
                long expectedBytes, string expectedDigest)
            {
                Assembly = assembly;
                assemblyIdentity = identity;
                fullPath = path;
                moduleVersionId = mvid;
                length = imageLength;
                lastWriteUtc = writeUtc;
                contentHash = (byte[])hash.Clone();
                backingContent = capturedContent;
                expectedSimpleName = expectedSimple;
                expectedFileName = expectedFile;
                expectedMvid = expectedModule;
                expectedLength = expectedBytes;
                expectedHash = expectedDigest;
            }

            internal static bool TryCapture(Assembly assembly,
                string simpleName, string fileName, Guid expectedMvid,
                long expectedLength, string expectedHash,
                out ImageCustody custody, out string error)
            {
                custody = null;
                error = "a required serializer backing image is unavailable";
                if (assembly == null || assembly.IsDynamic || assembly.ReflectionOnly)
                    return false;

                try
                {
                    AssemblyName identity = assembly.GetName();
                    Module module = assembly.ManifestModule;
                    Guid loadedMvid = module.ModuleVersionId;
                    string path = System.IO.Path.GetFullPath(assembly.Location);
                    if (!HasExactAssemblyIdentity(identity, simpleName) ||
                        loadedMvid != expectedMvid ||
                        !string.Equals(Path.GetFileName(path), fileName,
                            StringComparison.Ordinal))
                    {
                        error = "a serializer backing image has a foreign identity or MVID";
                        return false;
                    }

                    if (!TryReadFileIdentity(path, expectedLength, expectedHash,
                            out long observedLength, out DateTime writeUtc,
                            out byte[] hash,
                            out NativeBootstrapBackingContentSnapshot capturedContent))
                    {
                        error = "a serializer backing image does not match its installed bytes";
                        return false;
                    }

                    if (module.ModuleVersionId != loadedMvid)
                    {
                        error = "a serializer runtime module changed during image admission";
                        return false;
                    }

                    custody = new ImageCustody(assembly, identity.FullName, path,
                        loadedMvid, observedLength, writeUtc, hash, capturedContent,
                        simpleName,
                        fileName, expectedMvid, expectedLength, expectedHash);
                    if (!custody.IsCurrent(out error))
                    {
                        custody = null;
                        return false;
                    }
                    error = null;
                    return true;
                }
                catch (Exception exception)
                {
                    error = "serializer backing image identity could not be inspected: " +
                        exception.GetType().FullName;
                    return false;
                }
            }

            internal bool IsCurrent(out string error)
            {
                error = "an admitted serializer backing image changed";
                if (!IsUniqueLoadedIdentityCurrent(out error)) return false;
                if (backingContent != null)
                {
                    if (!backingContent.IsFileCurrent(fullPath, length,
                            lastWriteUtc, contentHash))
                    {
                        error = "an admitted serializer backing file changed after admission";
                        return false;
                    }
                }
                else if (!TryReadFileIdentity(fullPath, expectedLength, expectedHash,
                             out long currentLength, out DateTime currentWriteUtc,
                             out byte[] currentHash, out _) ||
                         currentLength != length || currentWriteUtc != lastWriteUtc ||
                         !BytesEqual(currentHash, contentHash))
                {
                    error = "an admitted serializer backing file changed after admission";
                    return false;
                }

                error = null;
                return true;
            }

            internal bool IsUniqueLoadedIdentityCurrent(out string error)
            {
                return IsUniqueLoadedIdentityCurrent(
                    AppDomain.CurrentDomain.GetAssemblies(), out error);
            }

            internal bool IsUniqueLoadedIdentityCurrent(Assembly[] loaded,
                out string error)
            {
                error = "an admitted serializer runtime assembly identity changed";
                try
                {
                    if (loaded == null) return false;
                    Assembly exact = null;
                    int matches = 0;
                    for (int index = 0; index < loaded.Length; index++)
                    {
                        Assembly candidate = loaded[index];
                        if (candidate == null) continue;
                        AssemblyName candidateName = candidate.GetName();
                        if (!string.Equals(candidateName.Name, expectedSimpleName,
                                StringComparison.Ordinal))
                            continue;
                        matches++;
                        exact = candidate;
                    }

                    if (matches != 1 || !ReferenceEquals(exact, Assembly) ||
                        exact.IsDynamic || exact.ReflectionOnly ||
                        !string.Equals(exact.GetName().FullName, assemblyIdentity,
                            StringComparison.Ordinal) ||
                        !HasExactAssemblyIdentity(exact.GetName(), expectedSimpleName) ||
                        !string.Equals(System.IO.Path.GetFullPath(exact.Location), fullPath,
                            StringComparison.Ordinal) ||
                        !string.Equals(System.IO.Path.GetFileName(exact.Location),
                            expectedFileName, StringComparison.Ordinal) ||
                        exact.ManifestModule.ModuleVersionId != moduleVersionId ||
                        moduleVersionId != expectedMvid)
                        return false;
                }
                catch (Exception) { return false; }

                error = null;
                return true;
            }
        }

        private static readonly MethodSpec[] FirstPassSpecs =
        {
            new MethodSpec(0x0600014A, "SmartSerializer", "Serialize",
                "System.Byte[]", new[] { "!!0" }, 1,
                GenericConstraint.ReferenceType, true),
            new MethodSpec(0x0600014B, "SmartSerializer", "Serialize",
                "System.Void", new[] { "!!0", "System.IO.Stream" }, 1,
                GenericConstraint.ReferenceType, true),
            new MethodSpec(0x0600014C, "SmartSerializer", "Deserialize",
                "!!0", new[] { "System.Byte[]" }, 1,
                GenericConstraint.DefaultConstructor, true),
            new MethodSpec(0x0600014D, "SmartSerializer", "Deserialize",
                "!!0", new[] { "System.IO.Stream" }, 1,
                GenericConstraint.DefaultConstructor, true),
            new MethodSpec(0x0600014F, "SmartSerializer", "SerializeInternal",
                "System.Void", new[] { "!!0", "System.IO.BinaryWriter",
                    "SmartSerializer+SerializerData" }, 1,
                GenericConstraint.ReferenceType, true),
            new MethodSpec(0x06000150, "SmartSerializer", "ClearCache",
                "System.Void", NoParameters, 0, GenericConstraint.None, true),
            new MethodSpec(0x06000151, "SmartSerializer", "GetSerializableFieldsForType",
                "System.Collections.Generic.List`1<System.Reflection.FieldInfo>",
                new[] { "System.Type" }, 0, GenericConstraint.None, true),
            new MethodSpec(0x06000152, "SmartSerializer", "GetFieldsHashesForType",
                "System.Collections.Generic.Dictionary`2<System.Int32,System.Reflection.FieldInfo>",
                new[] { "System.Type" }, 0, GenericConstraint.None, true),
            new MethodSpec(0x06000153, "SmartSerializer", "SerializeInternal",
                "System.Void", new[] { "System.Type", "System.Object",
                    "System.IO.BinaryWriter", "SmartSerializer+SerializerData" },
                0, GenericConstraint.None, true),
            new MethodSpec(0x06000154, "SmartSerializer", "TrySerializeObject",
                "System.Boolean", new[] { "System.Type", "System.IO.BinaryWriter",
                    "System.Object", "SmartSerializer+SerializerData" },
                0, GenericConstraint.None, true),
            new MethodSpec(0x06000155, "SmartSerializer", "DeserializeInternal",
                "!!0", new[] { "System.IO.BinaryReader",
                    "SmartSerializer+SerializerData" }, 1,
                GenericConstraint.DefaultConstructor, true),
            new MethodSpec(0x06000156, "SmartSerializer", "DeserializeInternal",
                "System.Object", new[] { "System.Type", "System.IO.BinaryReader",
                    "SmartSerializer+SerializerData" }, 0,
                GenericConstraint.None, true),
            new MethodSpec(0x06000157, "SmartSerializer", "DeserializeIntoInternal",
                "System.Object", new[] { "System.Object", "System.Type",
                    "System.IO.BinaryReader", "SmartSerializer+SerializerData" },
                0, GenericConstraint.None, true),
            new MethodSpec(0x06000158, "SmartSerializer", "DeserializeObject",
                "System.Object", new[] { "System.Type", "System.IO.BinaryReader",
                    "SmartSerializer+SerializerData" }, 0,
                GenericConstraint.None, true),
            new MethodSpec(0x06000159, "SmartSerializer", "ReadStringFromStream",
                "System.String", new[] { "System.IO.BinaryReader", "System.Boolean" },
                0, GenericConstraint.None, true),
            new MethodSpec(0x0600015A, "SmartSerializer", "ReadIndexedStringFromStream",
                "System.String", new[] { "System.IO.BinaryReader",
                    "SmartSerializer+SerializerData" }, 0,
                GenericConstraint.None, true),
            new MethodSpec(0x0600015B, "SmartSerializer", "WriteIndexedStringToStream",
                "System.Void", new[] { "System.String", "System.IO.BinaryWriter",
                    "SmartSerializer+SerializerData" }, 0,
                GenericConstraint.None, true),
            new MethodSpec(0x0600015C, "SmartSerializer", "WriteStringToStream",
                "System.Void", new[] { "System.String", "System.IO.BinaryWriter",
                    "System.Boolean" }, 0, GenericConstraint.None, true),
            new MethodSpec(0x0600015D, "SmartSerializer", "ReadHeader",
                "SmartSerializer+Header", new[] { "System.IO.BinaryReader" }, 0,
                GenericConstraint.None, true),
            new MethodSpec(0x0600015E, "SmartSerializer", "WriteHeader",
                "System.Void", new[] { "System.IO.BinaryWriter",
                    "SmartSerializer+Header" }, 0, GenericConstraint.None, true),
            new MethodSpec(0x0600015F, "SmartSerializer", "WriteSerializerData",
                "System.Void", new[] { "System.IO.BinaryWriter",
                    "SmartSerializer+SerializerData" }, 0,
                GenericConstraint.None, true),
            new MethodSpec(0x06000160, "SmartSerializer", "ReadSerializerData",
                "SmartSerializer+SerializerData", new[] { "System.IO.BinaryReader" }, 0,
                GenericConstraint.None, true),
            new MethodSpec(0x06000161, "SmartSerializer", "GetStableHashCode",
                "System.Int32", new[] { "System.String" }, 0,
                GenericConstraint.None, true),
            new MethodSpec(0x06000162, "SmartSerializer", ".cctor",
                "System.Void", NoParameters, 0, GenericConstraint.None, true),
            new MethodSpec(0x06000163, "SmartSerializer+Header", ".ctor",
                "System.Void", NoParameters, 0, GenericConstraint.None, false),
            new MethodSpec(0x06000164, "SmartSerializer+SerializerData", ".ctor",
                "System.Void", NoParameters, 0, GenericConstraint.None, false),
        };

        private static readonly MethodSpec[] UnitySpecs =
        {
            new MethodSpec(0x0600132B, "UnityEngine.Vector2", ".ctor",
                "System.Void", new[] { "System.Single", "System.Single" }, 0,
                GenericConstraint.None, false),
            new MethodSpec(0x06001339, "UnityEngine.Vector2", "Equals",
                "System.Boolean", new[] { "UnityEngine.Vector2" }, 0,
                GenericConstraint.None, false),
            new MethodSpec(0x06001356, "UnityEngine.Vector2", "get_zero",
                "UnityEngine.Vector2", NoParameters, 0,
                GenericConstraint.None, true),
            new MethodSpec(0x0600135E, "UnityEngine.Vector2", ".cctor",
                "System.Void", NoParameters, 0, GenericConstraint.None, true),
            new MethodSpec(0x0600126D, "UnityEngine.Vector3", ".ctor",
                "System.Void", new[] { "System.Single", "System.Single", "System.Single" },
                0, GenericConstraint.None, false),
            new MethodSpec(0x06001275, "UnityEngine.Vector3", "Equals",
                "System.Boolean", new[] { "UnityEngine.Vector3" }, 0,
                GenericConstraint.None, false),
            new MethodSpec(0x06001287, "UnityEngine.Vector3", "get_zero",
                "UnityEngine.Vector3", NoParameters, 0,
                GenericConstraint.None, true),
            new MethodSpec(0x0600129F, "UnityEngine.Vector3", ".cctor",
                "System.Void", NoParameters, 0, GenericConstraint.None, true),
            new MethodSpec(0x060012B1, "UnityEngine.Quaternion", ".ctor",
                "System.Void", new[] { "System.Single", "System.Single",
                    "System.Single", "System.Single" }, 0,
                GenericConstraint.None, false),
            new MethodSpec(0x060012B3, "UnityEngine.Quaternion", "get_identity",
                "UnityEngine.Quaternion", NoParameters, 0,
                GenericConstraint.None, true),
            new MethodSpec(0x060012CA, "UnityEngine.Quaternion", "Equals",
                "System.Boolean", new[] { "UnityEngine.Quaternion" }, 0,
                GenericConstraint.None, false),
            new MethodSpec(0x060012DC, "UnityEngine.Quaternion", ".cctor",
                "System.Void", NoParameters, 0, GenericConstraint.None, true),
        };

        internal static bool TryAdmit(
            NativeBootstrapH1ConstructionBackingEvidence backing,
            out NativeBootstrapH1SerializerClosureReceipt receipt,
            out string error)
        {
            receipt = null;
            error = "H1 serializer backing admission is unavailable";
            if (backing == null || backing.ImageAdmissionReceipt == null ||
                backing.TrustedEngineMethods == null ||
                backing.TrustedEngineMethods.Count != 2)
            {
                error = "H1 construction backing evidence is missing or incomplete";
                return false;
            }

            try
            {
                if (!backing.ImageAdmissionReceipt.IsBackingContentCurrent(out error))
                    return false;

                Assembly unityAssembly =
                    backing.TrustedEngineMethods[0]?.Module?.Assembly;
                if (unityAssembly == null ||
                    !ReferenceEquals(backing.TrustedEngineMethods[1]?.Module?.Assembly,
                        unityAssembly) ||
                    !backing.ImageAdmissionReceipt.ContainsAssembly(unityAssembly) ||
                    !string.Equals(unityAssembly.GetName().Name, UnitySimpleName,
                        StringComparison.Ordinal))
                {
                    error = "the admitted Unity backing assembly is unavailable or ambiguous";
                    return false;
                }
                if (!backing.ImageAdmissionReceipt.TryGetUnityImageAdmission(
                        unityAssembly,
                        out NativeBootstrapNativeConstructionImageAdmissionReceipt
                            .UnityImageAdmissionMode unityMode,
                        out NativeBootstrapUnityLoaderProjectionReceipt unityProjection,
                        out error))
                {
                    if (string.IsNullOrEmpty(error))
                        error = "the admitted Unity backing image mode is unavailable or ambiguous";
                    return false;
                }

                if (!TrySelectAlreadyLoadedFirstPass(out Assembly firstPassAssembly,
                        out error))
                    return false;
                Guid unityMvid = unityAssembly.ManifestModule.ModuleVersionId;
                Guid firstPassMvid = firstPassAssembly.ManifestModule.ModuleVersionId;
                if (!NativeBootstrapInstalledImageProfiles.TryGetH1Pair(unityMvid,
                        firstPassMvid, out string unitySha256,
                        out string firstPassSha256, out long firstPassLength))
                {
                    error = "the admitted Unity and firstpass images are not a reviewed H1 pair";
                    return false;
                }
                if (!ImageCustody.TryCapture(unityAssembly, UnitySimpleName,
                        UnityFileName, unityMvid, -1L, unitySha256,
                        out ImageCustody unityImage, out error))
                    return false;
                if (!ImageCustody.TryCapture(firstPassAssembly, FirstPassSimpleName,
                        FirstPassFileName, firstPassMvid, firstPassLength,
                        firstPassSha256, out ImageCustody firstPassImage, out error))
                    return false;

                if (!SameDirectory(unityImage.ImagePath, firstPassImage.ImagePath))
                {
                    error = "the firstpass and admitted Unity images are not from one managed directory";
                    return false;
                }

                // Resolve runtime members only after exact firstpass identity,
                // MVID, path, length, and SHA custody has been established.
                if (!TryResolveMethods(firstPassImage, FirstPassSpecs,
                        out MethodBase[] firstPassMethods, out error))
                    return false;

                MethodBase[] unityMethods;
                int[] unityTokens;
                if (unityMode ==
                    NativeBootstrapNativeConstructionImageAdmissionReceipt
                        .UnityImageAdmissionMode.OrdinaryFileBacked)
                {
                    if (unityProjection != null)
                    {
                        error = "ordinary Unity admission unexpectedly carries projected metadata";
                        return false;
                    }
                    if (!TryResolveMethods(unityImage, UnitySpecs,
                            out unityMethods, out error)) return false;
                    unityTokens = GetTokens(UnitySpecs);
                }
                else if (unityMode ==
                    NativeBootstrapNativeConstructionImageAdmissionReceipt
                        .UnityImageAdmissionMode.TrustedLoaderProjection)
                {
                    if (unityProjection == null ||
                        !ReferenceEquals(unityProjection.UnityAssembly, unityAssembly) ||
                        !string.Equals(Path.GetFullPath(unityProjection.UnityPath),
                            Path.GetFullPath(unityImage.ImagePath),
                            StringComparison.Ordinal))
                    {
                        error = "projected Unity receipt does not match the admitted backing image";
                        return false;
                    }
                    if (!TryResolveProjectedMethods(unityProjection, UnitySpecs,
                            out unityMethods, out unityTokens, out error)) return false;
                }
                else
                {
                    error = "the admitted Unity image mode is unsupported";
                    return false;
                }

                if (!backing.ImageAdmissionReceipt.IsBackingContentCurrent(out error) ||
                    !firstPassImage.IsCurrent(out error) ||
                    !unityImage.IsCurrent(out error))
                    return false;

                receipt = new NativeBootstrapH1SerializerClosureReceipt(
                    backing.ImageAdmissionReceipt, firstPassImage, unityImage,
                    firstPassMethods, unityMethods, GetTokens(FirstPassSpecs),
                    unityTokens);
                if (!receipt.IsCurrent(out error))
                {
                    receipt = null;
                    return false;
                }

                error = string.Empty;
                return true;
            }
            catch (Exception exception)
            {
                receipt = null;
                error = "H1 serializer backing could not be inspected safely: " +
                    exception.GetType().FullName;
                return false;
            }
        }

        internal static bool IsCurrent(
            NativeBootstrapH1SerializerClosureReceipt receipt, out string error)
        {
            if (receipt == null)
            {
                error = "H1 serializer closure receipt is missing";
                return false;
            }
            try { return receipt.IsCurrent(out error); }
            catch (Exception exception)
            {
                error = "H1 serializer closure currentness could not be checked safely: " +
                    exception.GetType().FullName;
                return false;
            }
        }

        internal static bool IsRuntimeIdentityCurrent(
            NativeBootstrapH1SerializerClosureReceipt receipt, out string error)
        {
            if (receipt == null)
            {
                error = "H1 serializer closure receipt is missing";
                return false;
            }
            try { return receipt.IsRuntimeIdentityCurrent(out error); }
            catch (Exception exception)
            {
                error = "H1 serializer closure runtime identity could not be checked safely: " +
                    exception.GetType().FullName;
                return false;
            }
        }

        internal static bool IsRuntimeIdentityCurrent(
            NativeBootstrapH1SerializerClosureReceipt receipt,
            Assembly[] loadedAssemblies, out string error)
        {
            if (receipt == null)
            {
                error = "H1 serializer closure receipt is missing";
                return false;
            }
            try
            {
                return receipt.IsRuntimeIdentityCurrent(loadedAssemblies,
                    out error);
            }
            catch (Exception exception)
            {
                error = "H1 serializer closure runtime identity could not be checked safely: " +
                    exception.GetType().FullName;
                return false;
            }
        }

        /// <summary>
        /// Passively resolves the closed generic wrappers and code-owned
        /// primitive DTO constructors used by H1's fixed serializer recipe.
        /// These identities are distinct from the generic definitions retained
        /// by the raw backing receipt; this method never invokes a wrapper,
        /// serializer, constructor, or static initializer.
        /// </summary>
        internal static bool TryResolveH1ExecutableUses(
            NativeBootstrapH1SerializerClosureReceipt closure,
            out MethodBase[] closedWrappers,
            out MethodBase[] probeConstructors, out string error)
        {
            closedWrappers = null;
            probeConstructors = null;
            error = "the exact H1 serializer executable-use recipe is unavailable";
            if (closure == null || !IsCurrent(closure, out error))
            {
                if (string.IsNullOrEmpty(error))
                    error = "the exact H1 serializer closure receipt is missing";
                return false;
            }

            try
            {
                Type gameSaveType = typeof(GameSave);
                Type probeType = typeof(
                    GraveyardKeeperCoop.Multiplayer.Persistence.NativeSerializerWireProfileProbe);
                Type probeRecordType = GetExactProbeType(probeType, "ProbeRecord");
                Type probeChildType = GetExactProbeType(probeType, "ProbeChild");
                if (gameSaveType == null || probeType == null ||
                    !closure.ContainsNativeAssembly(gameSaveType.Assembly) ||
                    !IsExactProbeType(probeType, probeRecordType, "ProbeRecord") ||
                    !IsExactProbeType(probeType, probeChildType, "ProbeChild"))
                {
                    error = "an H1 serializer generic argument is outside its fixed admitted type scope";
                    return false;
                }

                if (!TryResolveProbeConstructor(probeRecordType,
                        out ConstructorInfo probeRecordConstructor, out error) ||
                    !TryResolveProbeConstructor(probeChildType,
                        out ConstructorInfo probeChildConstructor, out error))
                    return false;

                int[] gameSaveTokens =
                {
                    0x0600014A, 0x0600014B, 0x0600014F, 0x0600014D,
                    0x06000155
                };
                int[] probeRecordTokens =
                {
                    0x0600014A, 0x0600014B, 0x0600014F, 0x0600014D,
                    0x06000155, 0x0600014C
                };
                var resolved = new MethodBase[11];
                int index = 0;
                for (int tokenIndex = 0; tokenIndex < gameSaveTokens.Length;
                    tokenIndex++)
                {
                    if (!TryCloseSerializerWrapper(closure,
                            gameSaveTokens[tokenIndex], gameSaveType,
                            out MethodInfo method, out error))
                        return false;
                    resolved[index++] = method;
                }
                for (int tokenIndex = 0; tokenIndex < probeRecordTokens.Length;
                    tokenIndex++)
                {
                    if (!TryCloseSerializerWrapper(closure,
                            probeRecordTokens[tokenIndex], probeRecordType,
                            out MethodInfo method, out error))
                        return false;
                    resolved[index++] = method;
                }

                var constructors = new MethodBase[]
                {
                    probeRecordConstructor,
                    probeChildConstructor
                };
                if (index != 11 || resolved.Length != 11 || constructors.Length != 2 ||
                    !IsCurrent(closure, out error))
                {
                    closedWrappers = null;
                    probeConstructors = null;
                    if (string.IsNullOrEmpty(error))
                        error = "the H1 serializer executable-use receipt changed during resolution";
                    return false;
                }

                closedWrappers = resolved;
                probeConstructors = constructors;
                error = string.Empty;
                return true;
            }
            catch (Exception exception)
            {
                closedWrappers = null;
                probeConstructors = null;
                error = "H1 serializer executable-use identities could not be resolved safely: " +
                    exception.GetType().FullName;
                return false;
            }
        }

        private static Type GetExactProbeType(Type probeType, string name)
        {
            return probeType?.GetNestedType(name,
                BindingFlags.NonPublic | BindingFlags.Public);
        }

        private static bool IsExactProbeType(Type probeType, Type candidate,
            string exactName)
        {
            return probeType != null && candidate != null &&
                ReferenceEquals(candidate.DeclaringType, probeType) &&
                ReferenceEquals(candidate.Assembly, probeType.Assembly) &&
                string.Equals(candidate.Name, exactName, StringComparison.Ordinal) &&
                candidate.IsClass && candidate.IsSealed && candidate.IsNestedPrivate &&
                !candidate.IsGenericType && !candidate.ContainsGenericParameters &&
                candidate.TypeInitializer == null;
        }

        private static bool TryResolveProbeConstructor(Type probeType,
            out ConstructorInfo constructor, out string error)
        {
            constructor = null;
            error = "a required code-owned H1 primitive probe constructor is unavailable";
            if (probeType == null || probeType.TypeInitializer != null ||
                !probeType.IsClass || !probeType.IsSealed ||
                probeType.ContainsGenericParameters)
                return false;

            ConstructorInfo[] constructors = probeType.GetConstructors(
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic |
                BindingFlags.DeclaredOnly);
            if (constructors == null || constructors.Length != 1)
            {
                error = "a primitive probe type has an unexpected constructor surface";
                return false;
            }

            ConstructorInfo candidate = constructors[0];
            if (candidate == null || candidate.IsStatic || candidate.IsGenericMethod ||
                !ReferenceEquals(candidate.DeclaringType, probeType) ||
                candidate.GetParameters().Length != 0 ||
                candidate.MetadataToken <= 0 ||
                !ReferenceEquals(candidate.Module.Assembly, probeType.Assembly))
            {
                error = "a primitive probe parameterless constructor identity is unexpected";
                return false;
            }

            constructor = candidate;
            error = string.Empty;
            return true;
        }

        private static bool TryCloseSerializerWrapper(
            NativeBootstrapH1SerializerClosureReceipt closure, int token,
            Type genericArgument, out MethodInfo closedMethod, out string error)
        {
            closedMethod = null;
            error = "an exact H1 closed SmartSerializer wrapper is unavailable";
            if (closure == null || genericArgument == null ||
                !TryGetAdmittedGenericDefinition(closure, token,
                    out MethodInfo definition, out error))
                return false;

            try
            {
                MethodInfo closed = definition.MakeGenericMethod(genericArgument);
                if (!IsExactClosedSerializerWrapper(definition, closed,
                        genericArgument, token))
                {
                    error = "a constructed H1 SmartSerializer wrapper differs from its exact definition";
                    return false;
                }
                closedMethod = closed;
                error = string.Empty;
                return true;
            }
            catch (Exception exception)
            {
                error = "an H1 SmartSerializer wrapper could not be closed safely: " +
                    exception.GetType().FullName;
                return false;
            }
        }

        private static bool TryGetAdmittedGenericDefinition(
            NativeBootstrapH1SerializerClosureReceipt closure, int token,
            out MethodInfo definition, out string error)
        {
            definition = null;
            error = "a required generic definition is absent from the admitted H1 closure";
            MethodBase match = null;
            IReadOnlyList<MethodBase> methods = closure?.FirstPassMethods;
            if (methods == null) return false;
            for (int index = 0; index < methods.Count; index++)
            {
                MethodBase candidate = methods[index];
                if (candidate == null) continue;
                int candidateToken;
                try { candidateToken = candidate.MetadataToken; }
                catch (Exception) { return false; }
                if (candidateToken != token) continue;
                if (match != null)
                {
                    error = "the admitted H1 closure has a duplicate generic method token";
                    return false;
                }
                match = candidate;
            }

            if (!(match is MethodInfo method) || !method.IsGenericMethodDefinition ||
                method.GetGenericArguments().Length != 1 || method.ContainsGenericParameters == false)
                return false;
            try
            {
                if (!ReferenceEquals(method.Module, typeof(SmartSerializer).Module) ||
                    !ReferenceEquals(method.DeclaringType, typeof(SmartSerializer)) ||
                    !ReferenceEquals(method.Module.Assembly,
                        closure.FirstPassMethods[0].Module.Assembly))
                {
                    error = "a generic definition is not the admitted firstpass SmartSerializer method";
                    return false;
                }
            }
            catch (Exception exception)
            {
                error = "a generic definition identity could not be inspected safely: " +
                    exception.GetType().FullName;
                return false;
            }

            definition = method;
            error = string.Empty;
            return true;
        }

        private static bool IsExactClosedSerializerWrapper(MethodInfo definition,
            MethodInfo closed, Type genericArgument, int token)
        {
            if (definition == null || closed == null || genericArgument == null ||
                !definition.IsGenericMethodDefinition || !closed.IsGenericMethod ||
                closed.IsGenericMethodDefinition || closed.ContainsGenericParameters ||
                !ReferenceEquals(closed.DeclaringType, definition.DeclaringType) ||
                !ReferenceEquals(closed.Module, definition.Module) ||
                closed.MetadataToken != token)
                return false;

            Type[] arguments = closed.GetGenericArguments();
            if (arguments.Length != 1 || !ReferenceEquals(arguments[0], genericArgument))
                return false;
            MethodInfo closedDefinition = closed.GetGenericMethodDefinition();
            if (!ReferenceEquals(closedDefinition.Module, definition.Module) ||
                closedDefinition.MetadataToken != definition.MetadataToken ||
                !ReferenceEquals(closedDefinition.DeclaringType, definition.DeclaringType))
                return false;

            ParameterInfo[] openParameters = definition.GetParameters();
            ParameterInfo[] closedParameters = closed.GetParameters();
            if (openParameters.Length != closedParameters.Length) return false;
            for (int index = 0; index < openParameters.Length; index++)
            {
                Type expected = ReplaceMethodGenericParameter(
                    openParameters[index].ParameterType, definition, genericArgument);
                if (expected == null || !ReferenceEquals(expected,
                        closedParameters[index].ParameterType))
                    return false;
            }

            Type expectedReturn = ReplaceMethodGenericParameter(definition.ReturnType,
                definition, genericArgument);
            return expectedReturn != null &&
                ReferenceEquals(expectedReturn, closed.ReturnType);
        }

        private static Type ReplaceMethodGenericParameter(Type openType,
            MethodInfo definition, Type genericArgument)
        {
            if (openType == null) return null;
            if (openType.IsGenericParameter &&
                ReferenceEquals(openType.DeclaringMethod, definition) &&
                openType.GenericParameterPosition == 0)
                return genericArgument;
            if (openType.IsByRef)
            {
                Type element = ReplaceMethodGenericParameter(openType.GetElementType(),
                    definition, genericArgument);
                return element == null ? null : element.MakeByRefType();
            }
            if (openType.IsPointer)
            {
                Type element = ReplaceMethodGenericParameter(openType.GetElementType(),
                    definition, genericArgument);
                return element == null ? null : element.MakePointerType();
            }
            if (openType.IsArray)
            {
                Type element = ReplaceMethodGenericParameter(openType.GetElementType(),
                    definition, genericArgument);
                if (element == null) return null;
                int rank = openType.GetArrayRank();
                return rank == 1 ? element.MakeArrayType() : element.MakeArrayType(rank);
            }
            return openType.ContainsGenericParameters ? null : openType;
        }

        private static bool TrySelectAlreadyLoadedFirstPass(out Assembly assembly,
            out string error)
        {
            assembly = null;
            error = "the exact already-loaded firstpass image is unavailable";
            Assembly[] loaded = AppDomain.CurrentDomain.GetAssemblies();
            Assembly selected = null;
            int matches = 0;
            try
            {
                for (int index = 0; index < loaded.Length; index++)
                {
                    Assembly candidate = loaded[index];
                    if (candidate == null || !string.Equals(LoadedAssemblyNames.SimpleName(candidate),
                            FirstPassSimpleName, StringComparison.Ordinal))
                        continue;
                    matches++;
                    selected = candidate;
                }
                if (matches != 1 || selected == null || selected.IsDynamic ||
                    selected.ReflectionOnly ||
                    !HasExactAssemblyIdentity(selected.GetName(), FirstPassSimpleName))
                {
                    error = matches == 0
                        ? "the firstpass image is not already loaded"
                        : "the already-loaded firstpass identity is duplicate, dynamic, or foreign";
                    return false;
                }
            }
            catch (Exception exception)
            {
                error = "the already-loaded firstpass identity could not be inspected: " +
                    exception.GetType().FullName;
                return false;
            }

            assembly = selected;
            error = null;
            return true;
        }

        private static bool TryResolveProjectedMethods(
            NativeBootstrapUnityLoaderProjectionReceipt projection,
            MethodSpec[] specs, out MethodBase[] methods, out int[] projectedTokens,
            out string error)
        {
            methods = null;
            projectedTokens = null;
            error = "the fixed Unity serializer projection map is unavailable";
            if (projection == null || specs == null || specs.Length != 12 ||
                !projection.IsIdentityCurrent(out error)) return false;

            var resolved = new MethodBase[specs.Length];
            var tokens = new int[specs.Length];
            var uniqueTokens = new HashSet<int>();
            for (int index = 0; index < specs.Length; index++)
            {
                MethodSpec spec = specs[index];
                if (!uniqueTokens.Add(spec.Token) ||
                    !projection.TryGetMappedRuntimeMethod(spec.Token,
                        spec.DeclaringType, spec.Name, spec.ReturnType,
                        spec.ParameterTypes, spec.IsStatic,
                        out MethodBase method, out int projectedToken, out error) ||
                    !MatchesMethod(method, spec, projection.UnityAssembly,
                        projectedToken, out error))
                {
                    error = "raw Unity MethodDef 0x" + spec.Token.ToString("X8",
                        CultureInfo.InvariantCulture) +
                        " has no exact projected H1 mapping: " + error;
                    return false;
                }
                resolved[index] = method;
                tokens[index] = projectedToken;
            }

            methods = resolved;
            projectedTokens = tokens;
            error = null;
            return true;
        }

        private static bool TryResolveMethods(ImageCustody image,
            MethodSpec[] specs, out MethodBase[] methods, out string error)
        {
            methods = null;
            error = "the fixed serializer method identity set is unavailable";
            if (image == null || specs == null || specs.Length == 0 ||
                !image.IsCurrent(out error))
                return false;

            Module module;
            try { module = image.Assembly.ManifestModule; }
            catch (Exception) { return false; }
            if (!ReferenceEquals(module.Assembly, image.Assembly) ||
                module.ModuleVersionId != image.ModuleVersionId)
            {
                error = "a serializer module is not the admitted runtime image";
                return false;
            }

            var resolved = new MethodBase[specs.Length];
            var tokens = new HashSet<int>();
            for (int index = 0; index < specs.Length; index++)
            {
                MethodSpec spec = specs[index];
                if (!tokens.Add(spec.Token))
                {
                    error = "the fixed serializer method token set contains duplicates";
                    return false;
                }

                MethodBase method;
                try { method = module.ResolveMethod(spec.Token); }
                catch (Exception exception)
                {
                    error = "a serializer runtime MethodDef could not be resolved: " +
                        exception.GetType().FullName;
                    return false;
                }
                if (!MatchesMethod(method, spec, image.Assembly, spec.Token,
                        out error))
                {
                    error = "MethodDef 0x" + spec.Token.ToString("X8",
                        CultureInfo.InvariantCulture) + " was refused: " + error;
                    return false;
                }
                resolved[index] = method;
            }

            methods = resolved;
            error = null;
            return true;
        }

        private static bool MatchesMethod(MethodBase method, MethodSpec spec,
            Assembly owner, int expectedMetadataToken, out string error)
        {
            error = "a serializer method token does not match its reviewed type/signature";
            if (method == null) return false;
            try
            {
                Type declaringType = method.DeclaringType;
                if (!ReferenceEquals(method.Module, owner.ManifestModule) ||
                    method.MetadataToken != expectedMetadataToken ||
                    declaringType == null ||
                    !ReferenceEquals(declaringType.Assembly, owner) ||
                    !string.Equals(declaringType.FullName, spec.DeclaringType,
                        StringComparison.Ordinal) ||
                    !string.Equals(method.Name, spec.Name, StringComparison.Ordinal) ||
                    method.IsStatic != spec.IsStatic)
                {
                    error = "runtime MethodBase type/name/static identity differs";
                    return false;
                }
                if (!HasExpectedGenericShape(method, spec))
                {
                    error = "generic arity or constraint differs";
                    return false;
                }
                if (!MatchesSignature(method, spec, owner, out error))
                    return false;
            }
            catch (Exception exception)
            {
                error = "a serializer runtime signature could not be inspected safely: " +
                    exception.GetType().FullName;
                return false;
            }
            error = null;
            return true;
        }

        private static bool MatchesSignature(MethodBase method, MethodSpec spec,
            Assembly owner, out string error)
        {
            error = "a serializer runtime signature differs from the reviewed closure";
            ParameterInfo[] parameters = method.GetParameters();
            if (parameters.Length != spec.ParameterTypes.Length)
            {
                error = "parameter count differs: " + parameters.Length.ToString(
                    CultureInfo.InvariantCulture);
                return false;
            }
            for (int index = 0; index < parameters.Length; index++)
                if (!MatchesType(parameters[index].ParameterType,
                        spec.ParameterTypes[index], method, owner))
                {
                    error = "parameter " + index.ToString(CultureInfo.InvariantCulture) +
                        " differs: " + TypeShape(parameters[index].ParameterType) +
                        " (" + parameters[index].ParameterType.AssemblyQualifiedName +
                        ") expected " + spec.ParameterTypes[index];
                    return false;
                }

            string returnType;
            if (method is ConstructorInfo) returnType = "System.Void";
            else if (method is MethodInfo info)
                returnType = TypeShape(info.ReturnType);
            else return false;
            if (!string.Equals(returnType, spec.ReturnType, StringComparison.Ordinal))
            {
                error = "return type differs: " + returnType + " expected " +
                    spec.ReturnType;
                return false;
            }

            if (!TypeBelongsToAdmittedScope(method.DeclaringType, owner))
            {
                error = "declaring type is outside admitted scope";
                return false;
            }
            for (int index = 0; index < parameters.Length; index++)
                if (!TypeBelongsToAdmittedScope(parameters[index].ParameterType,
                        owner, method))
                {
                    error = "parameter " + index.ToString(CultureInfo.InvariantCulture) +
                        " is outside admitted scope: " +
                        TypeShape(parameters[index].ParameterType);
                    return false;
                }
            if (method is MethodInfo returnInfo &&
                !TypeBelongsToAdmittedScope(returnInfo.ReturnType, owner, method))
            {
                error = "return type is outside admitted scope: " +
                    TypeShape(returnInfo.ReturnType);
                return false;
            }

            error = null;
            return true;
        }

        private static bool MatchesType(Type actual, string expected,
            MethodBase context, Assembly owner)
        {
            return actual != null &&
                string.Equals(TypeShape(actual), expected, StringComparison.Ordinal) &&
                TypeBelongsToAdmittedScope(actual, owner, context);
        }

        private static string TypeShape(Type type)
        {
            if (type == null) return string.Empty;
            if (type.IsByRef) return TypeShape(type.GetElementType()) + "&";
            if (type.IsPointer) return TypeShape(type.GetElementType()) + "*";
            if (type.IsArray)
            {
                int rank = type.GetArrayRank();
                return TypeShape(type.GetElementType()) +
                    (rank == 1 ? "[]" : "[" + new string(',', rank - 1) + "]");
            }
            if (type.IsGenericParameter)
                return (type.DeclaringMethod == null ? "!" : "!!") +
                    type.GenericParameterPosition.ToString(CultureInfo.InvariantCulture);
            if (type.IsGenericType)
            {
                Type definition = type.GetGenericTypeDefinition();
                Type[] arguments = type.GetGenericArguments();
                var result = new StringBuilder(definition.FullName).Append('<');
                for (int index = 0; index < arguments.Length; index++)
                {
                    if (index != 0) result.Append(',');
                    result.Append(TypeShape(arguments[index]));
                }
                return result.Append('>').ToString();
            }
            return type.FullName ?? string.Empty;
        }

        private static bool TypeBelongsToAdmittedScope(Type type, Assembly owner,
            MethodBase context = null)
        {
            if (type == null) return false;
            if (type.IsByRef || type.IsPointer || type.IsArray)
                return TypeBelongsToAdmittedScope(type.GetElementType(), owner, context);
            if (type.IsGenericParameter)
            {
                return type.DeclaringMethod != null && context is MethodInfo method &&
                    method.IsGenericMethodDefinition &&
                    type.GenericParameterPosition >= 0 &&
                    type.GenericParameterPosition < method.GetGenericArguments().Length &&
                    string.Equals(type.Name, "T", StringComparison.Ordinal);
            }
            if (type.IsGenericType)
            {
                Type definition = type.GetGenericTypeDefinition();
                if (!ReferenceEquals(definition.Assembly, typeof(object).Assembly) ||
                    !string.Equals(definition.FullName,
                        "System.Collections.Generic.List`1", StringComparison.Ordinal) &&
                    !string.Equals(definition.FullName,
                        "System.Collections.Generic.Dictionary`2", StringComparison.Ordinal))
                    return false;
                Type[] arguments = type.GetGenericArguments();
                for (int index = 0; index < arguments.Length; index++)
                    if (!TypeBelongsToAdmittedScope(arguments[index], owner, context))
                        return false;
                return true;
            }

            string fullName = type.FullName;
            if (string.IsNullOrEmpty(fullName)) return false;
            if (fullName.StartsWith("UnityEngine.", StringComparison.Ordinal))
                return string.Equals(owner.GetName().Name, UnitySimpleName,
                        StringComparison.Ordinal) &&
                    ReferenceEquals(type.Assembly, owner);
            if (string.Equals(fullName, "SmartSerializer", StringComparison.Ordinal) ||
                fullName.StartsWith("SmartSerializer+", StringComparison.Ordinal))
                return ReferenceEquals(type.Assembly, owner);
            return ReferenceEquals(type.Assembly, typeof(object).Assembly);
        }

        private static bool HasExpectedGenericShape(MethodBase method, MethodSpec spec)
        {
            if (spec.GenericArity == 0)
            {
                if (method is ConstructorInfo) return true;
                return method is MethodInfo nongeneric && !nongeneric.IsGenericMethod;
            }
            if (!(method is MethodInfo info)) return false;
            if (!info.IsGenericMethodDefinition ||
                info.GetGenericArguments().Length != spec.GenericArity)
                return false;
            Type[] arguments = info.GetGenericArguments();
            if (arguments.Length != 1 || arguments[0].GenericParameterPosition != 0 ||
                !string.Equals(arguments[0].Name, "T", StringComparison.Ordinal) ||
                arguments[0].GetGenericParameterConstraints().Length != 0)
                return false;

            GenericParameterAttributes attributes = arguments[0].GenericParameterAttributes;
            switch (spec.GenericConstraint)
            {
                case GenericConstraint.ReferenceType:
                    return attributes == GenericParameterAttributes.ReferenceTypeConstraint;
                case GenericConstraint.DefaultConstructor:
                    return attributes == GenericParameterAttributes.DefaultConstructorConstraint;
                default:
                    return false;
            }
        }

        private static bool HasExactAssemblyIdentity(AssemblyName identity,
            string simpleName)
        {
            if (identity == null || !string.Equals(identity.Name, simpleName,
                    StringComparison.Ordinal) || identity.Version != new Version(0, 0, 0, 0) ||
                !string.IsNullOrEmpty(identity.CultureName) ||
                identity.ContentType != AssemblyContentType.Default)
                return false;
            byte[] publicKey = identity.GetPublicKey();
            byte[] token = identity.GetPublicKeyToken();
            return (publicKey == null || publicKey.Length == 0) &&
                (token == null || token.Length == 0) &&
                ((int)identity.Flags == 0 || (int)identity.Flags == 1);
        }

        private static bool TryReadFileIdentity(string path, long requiredLength,
            string expectedHash, out long length, out DateTime lastWriteUtc,
            out byte[] contentHash,
            out NativeBootstrapBackingContentSnapshot backingContent)
        {
            length = 0;
            lastWriteUtc = default(DateTime);
            contentHash = null;
            backingContent = null;
            try
            {
                var before = new FileInfo(path);
                before.Refresh();
                if (!before.Exists || before.Length <= 0 ||
                    before.Length > MaximumImageLength ||
                    requiredLength >= 0 && before.Length != requiredLength)
                    return false;

                long expectedBytes = before.Length;
                DateTime expectedWrite = before.LastWriteTimeUtc;
                using (var stream = new FileStream(path, FileMode.Open,
                           FileAccess.Read, FileShare.Read))
                {
                    byte[] digest;
                    if (expectedBytes <= NativeBootstrapBackingContentSnapshot
                            .MaximumRetainedBytes)
                    {
                        byte[] capturedBytes = new byte[checked((int)expectedBytes)];
                        int offset = 0;
                        while (offset < capturedBytes.Length)
                        {
                            int read = stream.Read(capturedBytes, offset,
                                capturedBytes.Length - offset);
                            if (read <= 0) return false;
                            offset += read;
                        }
                        if (stream.Length != expectedBytes ||
                            stream.ReadByte() != -1 || stream.Length != expectedBytes)
                            return false;
                        using (SHA256 sha = SHA256.Create())
                            digest = sha.ComputeHash(capturedBytes);
                        if (!MatchesSha256(digest, expectedHash)) return false;
                        backingContent = NativeBootstrapBackingContentSnapshot.TryCreate(
                            capturedBytes, digest, expectedBytes);
                    }
                    else if (!NativeBootstrapNativeConstructionImageAdmissionReceipt
                                 .TryComputeHashOfExactLength(stream, expectedBytes,
                                     out digest) ||
                             !MatchesSha256(digest, expectedHash))
                    {
                        return false;
                    }
                    contentHash = digest;
                }

                var after = new FileInfo(path);
                after.Refresh();
                if (!after.Exists || after.Length != expectedBytes ||
                    after.LastWriteTimeUtc != expectedWrite)
                    return false;
                length = expectedBytes;
                lastWriteUtc = expectedWrite;
                return true;
            }
            catch (Exception) { return false; }
        }

        private static bool MatchesSha256(byte[] hash, string expected)
        {
            if (hash == null || string.IsNullOrEmpty(expected) ||
                expected.Length != hash.Length * 2)
                return false;
            for (int index = 0; index < hash.Length; index++)
            {
                string pair = hash[index].ToString("X2", CultureInfo.InvariantCulture);
                if (expected[index * 2] != pair[0] || expected[index * 2 + 1] != pair[1])
                    return false;
            }
            return true;
        }

        private static bool BytesEqual(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != right.Length)
                return false;
            for (int index = 0; index < left.Length; index++)
                if (left[index] != right[index]) return false;
            return true;
        }

        private static bool SameDirectory(string leftPath, string rightPath)
        {
            try
            {
                return string.Equals(Path.GetDirectoryName(Path.GetFullPath(leftPath)),
                    Path.GetDirectoryName(Path.GetFullPath(rightPath)),
                    StringComparison.Ordinal);
            }
            catch (Exception) { return false; }
        }

        private static int[] GetTokens(MethodSpec[] specs)
        {
            var tokens = new int[specs.Length];
            for (int index = 0; index < specs.Length; index++)
                tokens[index] = specs[index].Token;
            return tokens;
        }
    }
}
