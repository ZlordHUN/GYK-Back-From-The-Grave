using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Mono.Collections.Generic;
using Mono.Cecil;
using Mono.Cecil.Cil;
using CecilMethodAttributes = Mono.Cecil.MethodAttributes;
using ReflectionMethodAttributes = System.Reflection.MethodAttributes;
using CecilMethodBody = Mono.Cecil.Cil.MethodBody;
using ReflectionMethodBody = System.Reflection.MethodBody;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Reconstructs the reviewed BepInEx 5.4.23.2 or 5.4.23.5 Unity entrypoint
    /// injection in a detached Cecil view. This is a compatibility receipt
    /// under the repository's trusted-loader assumption; it is not a capture
    /// of the loaded image bytes or proof against hostile in-process code.
    /// </summary>
    internal sealed class NativeBootstrapUnityLoaderProjectionSnapshot : IDisposable
    {
        internal sealed class MethodMapping
        {
            internal readonly int RawToken;
            internal readonly int ProjectedToken;
            internal readonly string Key;
            internal readonly int ReturnAttributes;
            internal readonly bool HasCustomModifiers;
            internal readonly bool FallbackReviewed;

            internal MethodMapping(int rawToken, int projectedToken, string key,
                int returnAttributes, bool hasCustomModifiers,
                bool fallbackReviewed)
            {
                RawToken = rawToken;
                ProjectedToken = projectedToken;
                Key = key;
                ReturnAttributes = returnAttributes;
                HasCustomModifiers = hasCustomModifiers;
                FallbackReviewed = fallbackReviewed;
            }
        }

        internal sealed class FieldMapping
        {
            internal readonly int RawToken;
            internal readonly int ProjectedToken;
            internal readonly string Key;
            internal readonly bool HasCustomModifiers;
            internal bool FallbackReviewed;

            internal FieldMapping(int rawToken, int projectedToken, string key,
                bool hasCustomModifiers, bool fallbackReviewed)
            {
                RawToken = rawToken;
                ProjectedToken = projectedToken;
                Key = key;
                HasCustomModifiers = hasCustomModifiers;
                FallbackReviewed = fallbackReviewed;
            }
        }

        internal AssemblyDefinition Definition { get; }
        internal NativeBootstrapUnityLoaderProjectionReceipt Receipt { get; }
        internal byte[] RawBytes { get; }
        internal byte[] RawHash { get; }
        internal long Length { get; }
        internal DateTime LastWriteUtc { get; }
        internal string Path { get; }

        private readonly AssemblyDefinition rawDefinition;
        private readonly MemoryStream rawStream;
        private readonly MemoryStream projectedStream;
        private readonly IAssemblyResolver resolver;
        private readonly MethodMapping[] mappings;
        private readonly FieldMapping[] fieldMappings;

        private NativeBootstrapUnityLoaderProjectionSnapshot(string path,
            byte[] rawBytes, byte[] rawHash, long length, DateTime lastWriteUtc,
            AssemblyDefinition rawImage, MemoryStream rawImageStream,
            AssemblyDefinition projectedImage, MemoryStream projectedImageStream,
            IAssemblyResolver assemblyResolver,
            NativeBootstrapUnityLoaderProjectionReceipt receipt,
            MethodMapping[] methodMappings, FieldMapping[] mappedFields)
        {
            Path = path;
            RawBytes = rawBytes;
            RawHash = rawHash;
            Length = length;
            LastWriteUtc = lastWriteUtc;
            rawDefinition = rawImage;
            rawStream = rawImageStream;
            Definition = projectedImage;
            projectedStream = projectedImageStream;
            resolver = assemblyResolver;
            Receipt = receipt;
            mappings = methodMappings;
            fieldMappings = mappedFields;
        }

        internal static bool TryCreate(string nativeImagePath,
            Assembly unityRuntime, Assembly[] loadedAssemblies,
            out NativeBootstrapUnityLoaderProjectionSnapshot snapshot,
            out NativeBootstrapNativeConstructionMetadataPreflight.Image coreImage,
            out string error)
        {
            snapshot = null;
            coreImage = null;
            error = "the exact pinned Unity runtime image is unavailable";
            if (unityRuntime == null || unityRuntime.IsDynamic ||
                string.IsNullOrEmpty(nativeImagePath)) return false;

            AssemblyDefinition rawDefinition = null;
            AssemblyDefinition projectedDefinition = null;
            MemoryStream rawStream = null;
            MemoryStream projectedStream = null;
            var resolver = new NoResolveAssemblyResolver();
            NativeBootstrapUnityLoaderProjectionReceipt receipt = null;
            NativeBootstrapNativeConstructionMetadataPreflight.Image admittedCoreImage =
                null;
            try
            {
                string nativePath = System.IO.Path.GetFullPath(nativeImagePath);
                string managedDirectory = System.IO.Path.GetDirectoryName(nativePath);
                string unityPath = System.IO.Path.Combine(managedDirectory,
                    UnityFileName);
                string loadedUnityPath = System.IO.Path.GetFullPath(unityRuntime.Location);
                if (!string.Equals(loadedUnityPath, unityPath, StringComparison.Ordinal))
                {
                    error = "Unity Assembly.Location does not match the native managed directory";
                    return false;
                }

                Module unityModule = unityRuntime.ManifestModule;
                if (!NativeBootstrapInstalledImageProfiles.TryGetUnityCorePin(
                        unityModule.ModuleVersionId, out string unityExpectedHash,
                        out _))
                {
                    error = "loaded Unity MVID does not match a pinned CoreModule profile";
                    return false;
                }
                if (!TryCaptureFile(unityPath, unityExpectedHash, out byte[] unityBytes,
                        out byte[] unityHash, out long unityLength,
                        out DateTime unityWriteUtc, out error)) return false;
                NativeBootstrapBackingContentSnapshot unityBackingContent =
                    NativeBootstrapBackingContentSnapshot.TryCreate(unityBytes,
                        unityHash, unityLength);

                AssemblyName unityIdentity = unityRuntime.GetName();
                if (!HasExactUnityIdentity(unityIdentity) ||
                    !string.Equals(unityModule.ScopeName, UnityFileName,
                        StringComparison.Ordinal))
                {
                    error = "loaded Unity identity or MVID does not match the pinned CoreModule";
                    return false;
                }

                if (!TryCaptureLoaderCustody(nativePath, loadedAssemblies,
                        out NativeBootstrapUnityLoaderProjectionReceipt.LoaderCustody
                            preloaderCustody,
                        out NativeBootstrapUnityLoaderProjectionReceipt.LoaderCustody
                            bepinexCustody,
                        out AssemblyDefinition preloaderDefinition,
                        out AssemblyDefinition bepinexDefinition,
                        out MemoryStream preloaderStream,
                        out MemoryStream bepinexStream,
                        out IAssemblyResolver preloaderResolver,
                        out IAssemblyResolver bepinexResolver,
                        out MethodDefinition getLogEvents,
                        out MethodDefinition initialize,
                        out MethodDefinition start,
                        out error)) return false;

                try
                {
                    rawStream = new MemoryStream(unityBytes, false);
                    rawDefinition = AssemblyDefinition.ReadAssembly(rawStream,
                        new ReaderParameters
                        {
                            AssemblyResolver = resolver,
                            InMemory = true,
                            ReadSymbols = false,
                            ReadingMode = ReadingMode.Deferred,
                        });
                    if (!HasExactUnityDefinition(rawDefinition, unityIdentity,
                            unityModule, out error))
                    {
                        error = "raw Unity metadata identity check failed: " + error;
                        return false;
                    }

                    if (!TryCaptureMethodImplOptions(rawDefinition.MainModule,
                            loadedAssemblies, out admittedCoreImage,
                            out TypeDefinition methodImplOptions,
                            out AssemblyNameReference coreReference, out error))
                        return false;

                    MethodBase getLogEventsRuntime =
                        NativeBootstrapUnityLoaderProjectionReceipt.ResolveLoaderMethod(
                            preloaderCustody.Assembly, getLogEvents);
                    MethodBase initializeRuntime =
                        NativeBootstrapUnityLoaderProjectionReceipt.ResolveLoaderMethod(
                            bepinexCustody.Assembly, initialize);
                    MethodBase startRuntime =
                        NativeBootstrapUnityLoaderProjectionReceipt.ResolveLoaderMethod(
                            bepinexCustody.Assembly, start);
                    if (getLogEventsRuntime == null || initializeRuntime == null ||
                        startRuntime == null)
                    {
                        error = "the pinned loader MethodDefs do not resolve to their exact loaded MethodInfos";
                        return false;
                    }
                    if (!TryBuildProjectedView(unityBytes,
                            rawDefinition.MainModule, getLogEvents, initialize, start,
                            getLogEventsRuntime, initializeRuntime, startRuntime,
                            methodImplOptions, coreReference,
                            out projectedDefinition, out projectedStream,
                            out MethodMapping[] mappings,
                            out FieldMapping[] fieldMappings, out error)) return false;
                    if (!HasExactUnityDefinition(projectedDefinition, unityIdentity,
                            unityModule, out error))
                    {
                        error = "projected Unity metadata identity check failed: " + error;
                        return false;
                    }
                    if (!TryValidateRuntimeWatchedSurface(projectedDefinition.MainModule,
                            unityRuntime, projectedStream.ToArray(), mappings,
                            getLogEvents, initialize, start,
                            out error)) return false;

                    TypeDefinition projectedApplication = FindType(
                        projectedDefinition.MainModule, "UnityEngine.Application");
                    if (!TryFindMethod(projectedApplication, ".cctor", "System.Void",
                            Array.Empty<string>(), true,
                            out MethodDefinition projectedInitializer) ||
                        !projectedInitializer.HasBody ||
                        projectedInitializer.Body.MaxStackSize <= 0 ||
                        !TryExtractProjectedMethodIl(projectedStream.ToArray(),
                            projectedInitializer.RVA, out byte[] initializerIl))
                    {
                        error = "serialized Unity initializer has no bounded executable stack profile";
                        return false;
                    }

                    receipt = new NativeBootstrapUnityLoaderProjectionReceipt(
                        unityRuntime, unityModule, unityPath, unityLength,
                        unityWriteUtc, unityHash, unityBackingContent,
                        preloaderCustody, bepinexCustody,
                        getLogEvents, initialize, start,
                        projectedInitializer.Body.MaxStackSize, initializerIl,
                        mappings, fieldMappings);
                    if (!receipt.IsIdentityCurrent(out error)) return false;

                    snapshot = new NativeBootstrapUnityLoaderProjectionSnapshot(
                        unityPath, unityBytes, unityHash, unityLength,
                        unityWriteUtc, rawDefinition, rawStream,
                        projectedDefinition, projectedStream, resolver, receipt,
                        mappings, fieldMappings);
                    rawDefinition = null;
                    rawStream = null;
                    projectedDefinition = null;
                    projectedStream = null;
                    resolver = null;
                    receipt = null;
                    coreImage = admittedCoreImage;
                    admittedCoreImage = null;
                    error = null;
                    return true;
                }
                finally
                {
                    preloaderDefinition.Dispose();
                    bepinexDefinition.Dispose();
                    preloaderStream.Dispose();
                    bepinexStream.Dispose();
                    preloaderResolver.Dispose();
                    bepinexResolver.Dispose();
                }
            }
            catch (Exception exception)
            {
                error = "pinned Unity projection refused safely: " +
                    exception.GetType().FullName;
                return false;
            }
            finally
            {
                rawDefinition?.Dispose();
                projectedDefinition?.Dispose();
                rawStream?.Dispose();
                projectedStream?.Dispose();
                resolver?.Dispose();
                receipt?.Dispose();
                admittedCoreImage?.Dispose();
            }
        }

        internal bool TryGetMethodMapping(MethodBase runtimeMethod,
            out MethodMapping mapping, out MethodDefinition projectedDefinition,
            out string error)
        {
            mapping = null;
            projectedDefinition = null;
            error = "runtime Unity member is outside the finite mapped projection surface";
            if (runtimeMethod == null || !ReferenceEquals(runtimeMethod.Module,
                    Receipt.UnityModule)) return false;
            string key;
            try { key = MethodKey(runtimeMethod); }
            catch (Exception) { return false; }
            for (int index = 0; index < mappings.Length; index++)
            {
                MethodMapping candidate = mappings[index];
                if (!string.Equals(candidate.Key, key, StringComparison.Ordinal)) continue;
                if (mapping != null)
                {
                    mapping = null;
                    return false;
                }
                mapping = candidate;
            }
            if (mapping == null || runtimeMethod.MetadataToken != mapping.ProjectedToken)
            {
                mapping = null;
                error = "runtime Unity MethodDef does not match its explicit projected mapping";
                return false;
            }

            projectedDefinition = FindMethodByToken(Definition.MainModule,
                mapping.ProjectedToken);
            if (projectedDefinition == null ||
                !string.Equals(MethodKey(projectedDefinition), mapping.Key,
                    StringComparison.Ordinal))
            {
                mapping = null;
                projectedDefinition = null;
                error = "projected Unity MethodDef mapping is absent or ambiguous";
                return false;
            }
            error = null;
            return true;
        }

        internal bool IsCurrent(out string error)
        {
            return Receipt.IsCurrent(out error);
        }

        internal bool TryGetMappedRuntimeMethod(int rawToken, string declaringType,
            string methodName, string returnType, string[] parameterTypes,
            bool isStatic, out MethodBase runtimeMethod, out int projectedToken,
            out string error)
        {
            runtimeMethod = null;
            projectedToken = 0;
            error = "raw Unity MethodDef has no exact reviewed projection mapping";
            MethodMapping found = null;
            for (int index = 0; index < mappings.Length; index++)
            {
                MethodMapping candidate = mappings[index];
                if (candidate.RawToken != rawToken ||
                    !MatchesMethodKey(candidate.Key, declaringType, methodName,
                        returnType, parameterTypes, isStatic)) continue;
                if (found != null)
                {
                    error = "raw Unity MethodDef maps to multiple projected members";
                    return false;
                }
                found = candidate;
            }
            if (found == null) return false;

            Type runtimeType = Receipt.UnityAssembly.GetType(declaringType,
                throwOnError: false, ignoreCase: false);
            if (runtimeType == null || !ReferenceEquals(runtimeType.Assembly,
                    Receipt.UnityAssembly) || !ReferenceEquals(runtimeType.Module,
                    Receipt.UnityModule)) return false;

            MethodBase[] candidates = GetDeclaredMethods(runtimeType);
            for (int index = 0; index < candidates.Length; index++)
            {
                MethodBase candidate = candidates[index];
                if (!string.Equals(MethodKey(candidate), found.Key,
                        StringComparison.Ordinal)) continue;
                if (runtimeMethod != null)
                {
                    runtimeMethod = null;
                    error = "projected Unity runtime method is ambiguous";
                    return false;
                }
                runtimeMethod = candidate;
            }
            if (runtimeMethod == null || runtimeMethod.MetadataToken !=
                    found.ProjectedToken || !ReferenceEquals(runtimeMethod.Module,
                    Receipt.UnityModule))
            {
                runtimeMethod = null;
                error = "loaded Unity method does not match the projected MethodDef token";
                return false;
            }
            if (!Receipt.IsIdentityCurrent(out error))
            {
                runtimeMethod = null;
                return false;
            }
            projectedToken = found.ProjectedToken;
            error = null;
            return true;
        }

        internal bool TryGetFallbackMetadata(MethodBase runtimeMethod,
            out int returnAttributes, out bool hasCustomModifiers,
            out string error)
        {
            returnAttributes = 0;
            hasCustomModifiers = true;
            error = "runtime Unity method is not a reviewed fallback member";
            if (!TryGetMethodMapping(runtimeMethod, out MethodMapping mapping,
                    out _, out error) || !mapping.FallbackReviewed ||
                !Receipt.IsIdentityCurrent(out error)) return false;
            returnAttributes = mapping.ReturnAttributes;
            hasCustomModifiers = mapping.HasCustomModifiers;
            error = null;
            return true;
        }

        public void Dispose()
        {
            Definition.Dispose();
            rawDefinition.Dispose();
            resolver.Dispose();
            projectedStream.Dispose();
            rawStream.Dispose();
            Receipt.Dispose();
        }

        private static readonly string UnityFileName = "UnityEngine.CoreModule.dll";
        private const long MaximumImageBytes = 268435456L;
        private const string PreloaderFileName = "BepInEx.Preloader.dll";
        private const string PreloaderSha256523 =
            "116F8B879B1B87566F5CE30106FC5D5718DA69D3870315D184A4460379A765C7";
        private static readonly Guid PreloaderMvid523 = new Guid(
            "47F85369-82F3-4F53-9E90-6B1B3B7C96A0");
        private const string PreloaderSha256525 =
            "55D3895351A9D16B63B6F35F1C01B44AC650979E853D0BD3A442B92A082AF64F";
        private static readonly Guid PreloaderMvid525 = new Guid(
            "79F09773-F5A2-4B6E-9759-C0F39217B691");
        private const string BepInExFileName = "BepInEx.dll";
        private const string BepInExSha256523 =
            "C65B42034BC8FFB9F0B336E416DC3884E3F99FC5A5A89EB1F2FF7868412322CD";
        private static readonly Guid BepInExMvid523 = new Guid(
            "9185A461-E2A5-4CD9-9ED3-B83EACE57B3D");
        private const string BepInExSha256525 =
            "8255B28902886085C578B9E427D3073C97002DB85176D2090CDEDA90EF14CE70";
        private static readonly Guid BepInExMvid525 = new Guid(
            "D1B92069-86C2-41DC-AD96-BB21EEE55A97");
        // 5.4.23.6 (official BepInEx_win_x64_5.4.23.6.zip, sha256 6c57a714...0a0755).
        // Its changes since 5.4.23.5 are preloader logging and macOS fixes; the
        // Chainloader entrypoint the preloader injects into UnityEngine.CoreModule
        // is unchanged (GitHub issue 29: every host new game was refused on it).
        private const string PreloaderSha256526 =
            "80ABC22C8D77622F1AF422686749F572A8EE6606B922B8346FE110C0F628817C";
        private static readonly Guid PreloaderMvid526 = new Guid(
            "DF4576AE-44F4-48BD-B445-2F19439D284C");
        private const string BepInExSha256526 =
            "780F175821781C14FDC349BF214603B7BAB594AC556AECB1F6679B80248133F0";
        private static readonly Guid BepInExMvid526 = new Guid(
            "83313E36-E388-498E-A597-9931CF0D08BB");

        /// <summary>The BepInEx releases with a reviewed loader pair, for players.</summary>
        internal const string ReviewedLoaderVersions = "5.4.23.2, 5.4.23.5 or 5.4.23.6";

        /// <summary>
        /// Whether the loaded BepInEx is one of the reviewed releases, by the same
        /// name and version selection the bootstrap uses. Read-only: it admits no
        /// custody, so a reviewed version can still be refused later on its files.
        /// </summary>
        internal static bool IsLoadedLoaderVersionReviewed(out string loadedVersion)
        {
            loadedVersion = null;
            Assembly[] loaded = AppDomain.CurrentDomain.GetAssemblies();
            for (int index = 0; index < loaded.Length; index++)
            {
                Assembly candidate = loaded[index];
                if (candidate == null || candidate.IsDynamic) continue;
                try
                {
                    if (LoadedAssemblyNames.SimpleName(candidate) == "BepInEx")
                        loadedVersion = candidate.GetName().Version?.ToString();
                }
                catch (Exception) { }
            }
            return TrySelectLoaderPair(loaded, null, null, out _, out _, out _,
                out _, out _);
        }

        private static readonly string[] WatchedTypes =
        {
            "UnityEngine.ISerializationCallbackReceiver",
            "UnityEngine.MonoBehaviour", "UnityEngine.Behaviour",
            "UnityEngine.Component", "UnityEngine.Object", "UnityEngine.Application",
            "UnityEngine.Vector2", "UnityEngine.Vector3", "UnityEngine.Quaternion",
            "UnityEngine.Mathf",
        };

        private static bool TryCaptureLoaderCustody(string nativeImagePath,
            Assembly[] loadedAssemblies,
            out NativeBootstrapUnityLoaderProjectionReceipt.LoaderCustody preloaderCustody,
            out NativeBootstrapUnityLoaderProjectionReceipt.LoaderCustody bepinexCustody,
            out AssemblyDefinition preloaderDefinition,
            out AssemblyDefinition bepinexDefinition,
            out MemoryStream preloaderStream, out MemoryStream bepinexStream,
            out IAssemblyResolver preloaderResolver,
            out IAssemblyResolver bepinexResolver,
            out MethodDefinition getLogEvents, out MethodDefinition initialize,
            out MethodDefinition start, out string error)
        {
            preloaderCustody = null;
            bepinexCustody = null;
            preloaderDefinition = null;
            bepinexDefinition = null;
            preloaderStream = null;
            bepinexStream = null;
            preloaderResolver = null;
            bepinexResolver = null;
            getLogEvents = null;
            initialize = null;
            start = null;
            error = "the exact loaded BepInEx loader pair is unavailable";
            string nativeDirectory = System.IO.Path.GetDirectoryName(
                System.IO.Path.GetFullPath(nativeImagePath));
            string gameDataDirectory = System.IO.Path.GetDirectoryName(nativeDirectory);
            string gameDirectory = System.IO.Path.GetDirectoryName(gameDataDirectory);
            if (string.IsNullOrEmpty(gameDirectory)) return false;
            string coreDirectory = System.IO.Path.Combine(gameDirectory,
                "BepInEx", "core");
            string preloaderPath = System.IO.Path.Combine(coreDirectory,
                PreloaderFileName);
            string bepinexPath = System.IO.Path.Combine(coreDirectory,
                BepInExFileName);

            if (!TrySelectLoaderPair(loadedAssemblies, preloaderPath, bepinexPath,
                    out Version loaderVersion, out Guid preloaderMvid,
                    out string preloaderHash, out Guid bepinexMvid,
                    out string bepinexHash))
            {
                error = "loaded BepInEx assemblies are not one exact reviewed version pair";
                return false;
            }
            byte[] preloaderBytes;
            byte[] bepinexBytes;
            if (!NativeBootstrapUnityLoaderProjectionReceipt.LoaderCustody.TryCapture(
                    loadedAssemblies, preloaderPath,
                    "BepInEx.Preloader", PreloaderFileName, loaderVersion,
                    preloaderMvid, preloaderHash, out preloaderCustody,
                    out preloaderBytes, out error) ||
                !NativeBootstrapUnityLoaderProjectionReceipt.LoaderCustody.TryCapture(
                    loadedAssemblies, bepinexPath,
                    "BepInEx", BepInExFileName, loaderVersion,
                    bepinexMvid, bepinexHash, out bepinexCustody,
                    out bepinexBytes, out error)) return false;

            preloaderResolver = new NoResolveAssemblyResolver();
            bepinexResolver = new NoResolveAssemblyResolver();
            preloaderStream = new MemoryStream(preloaderBytes, false);
            bepinexStream = new MemoryStream(bepinexBytes, false);
            try
            {
                preloaderDefinition = AssemblyDefinition.ReadAssembly(preloaderStream,
                    new ReaderParameters { AssemblyResolver = preloaderResolver,
                        InMemory = true, ReadSymbols = false,
                        ReadingMode = ReadingMode.Deferred });
                bepinexDefinition = AssemblyDefinition.ReadAssembly(bepinexStream,
                    new ReaderParameters { AssemblyResolver = bepinexResolver,
                        InMemory = true, ReadSymbols = false,
                        ReadingMode = ReadingMode.Deferred });
                if (preloaderDefinition.Modules.Count != 1 ||
                    bepinexDefinition.Modules.Count != 1 ||
                    preloaderDefinition.MainModule.Mvid != preloaderCustody.Mvid ||
                    bepinexDefinition.MainModule.Mvid != bepinexCustody.Mvid ||
                    !string.Equals(preloaderDefinition.Name.FullName,
                        preloaderCustody.Identity, StringComparison.Ordinal) ||
                    !string.Equals(bepinexDefinition.Name.FullName,
                        bepinexCustody.Identity, StringComparison.Ordinal) ||
                    !TryValidateLoaderArtifactPair(preloaderDefinition,
                        preloaderCustody.Hash, bepinexDefinition,
                        bepinexCustody.Hash, out _))
                {
                    error = "pinned BepInEx backing modules are malformed";
                    return false;
                }

                TypeDefinition listener = FindType(preloaderDefinition.MainModule,
                    "BepInEx.Preloader.PreloaderConsoleListener");
                TypeDefinition chainloader = FindType(bepinexDefinition.MainModule,
                    "BepInEx.Bootstrap.Chainloader");
                if (listener == null || chainloader == null ||
                    !TryFindMethod(listener, "get_LogEvents",
                        "System.Collections.Generic.List`1<BepInEx.Logging.LogEventArgs>",
                        Array.Empty<string>(), true,
                        out getLogEvents) ||
                    !TryFindMethod(chainloader, "Initialize", "System.Void",
                        new[] { "System.String", "System.Boolean",
                            "System.Collections.Generic.ICollection`1<BepInEx.Logging.LogEventArgs>" },
                        true, out initialize) ||
                    !TryFindMethod(chainloader, "Start", "System.Void",
                        Array.Empty<string>(), true, out start))
                {
                    error = "pinned BepInEx entrypoint operands do not have the reviewed methods";
                    return false;
                }
                if (!preloaderCustody.IsCurrent(out error) ||
                    !bepinexCustody.IsCurrent(out error)) return false;
                error = null;
                return true;
            }
            catch (Exception exception)
            {
                error = "pinned BepInEx metadata could not be read safely: " +
                    exception.GetType().FullName;
                return false;
            }
        }

        private static bool TrySelectLoaderPair(Assembly[] loadedAssemblies,
            string preloaderPath, string bepinexPath, out Version version,
            out Guid preloaderMvid, out string preloaderHash,
            out Guid bepinexMvid, out string bepinexHash)
        {
            version = null;
            preloaderMvid = Guid.Empty;
            preloaderHash = null;
            bepinexMvid = Guid.Empty;
            bepinexHash = null;
            Assembly preloader = null;
            Assembly bepinex = null;
            Assembly[] loaded = loadedAssemblies ?? AppDomain.CurrentDomain.GetAssemblies();
            int preloaderCount = 0;
            int bepinexCount = 0;
            for (int index = 0; index < loaded.Length; index++)
            {
                Assembly candidate = loaded[index];
                if (candidate == null || candidate.IsDynamic) continue;
                string name;
                try { name = LoadedAssemblyNames.SimpleName(candidate); }
                catch (Exception) { continue; }
                if (name == "BepInEx.Preloader")
                {
                    preloader = candidate;
                    preloaderCount++;
                }
                else if (name == "BepInEx")
                {
                    bepinex = candidate;
                    bepinexCount++;
                }
            }
            if (preloaderCount != 1 || bepinexCount != 1 || preloader == null ||
                bepinex == null) return false;
            Version preloaderVersion = preloader.GetName().Version;
            Version bepinexVersion = bepinex.GetName().Version;
            if (preloaderVersion == null || preloaderVersion != bepinexVersion) return false;
            if (preloaderVersion == new Version(5, 4, 23, 2))
            {
                version = preloaderVersion;
                preloaderMvid = PreloaderMvid523;
                preloaderHash = PreloaderSha256523;
                bepinexMvid = BepInExMvid523;
                bepinexHash = BepInExSha256523;
                return true;
            }
            if (preloaderVersion == new Version(5, 4, 23, 5))
            {
                version = preloaderVersion;
                preloaderMvid = PreloaderMvid525;
                preloaderHash = PreloaderSha256525;
                bepinexMvid = BepInExMvid525;
                bepinexHash = BepInExSha256525;
                return true;
            }
            if (preloaderVersion == new Version(5, 4, 23, 6))
            {
                version = preloaderVersion;
                preloaderMvid = PreloaderMvid526;
                preloaderHash = PreloaderSha256526;
                bepinexMvid = BepInExMvid526;
                bepinexHash = BepInExSha256526;
                return true;
            }
            return false;
        }

        private static bool HasExactCounterpartReference(
            AssemblyDefinition definition, string targetName, Version version,
            bool required)
        {
            int matches = 0;
            for (int index = 0; index < definition.MainModule.AssemblyReferences.Count;
                index++)
            {
                AssemblyNameReference reference =
                    definition.MainModule.AssemblyReferences[index];
                if (!string.Equals(reference.Name, targetName,
                        StringComparison.Ordinal)) continue;
                matches++;
                if (reference.Version != version ||
                    !string.IsNullOrEmpty(reference.Culture) ||
                    (reference.PublicKeyToken ?? Array.Empty<byte>()).Length != 0)
                    return false;
            }
            return matches == 1 || !required && matches == 0;
        }

        internal static bool TryValidateLoaderArtifactPair(
            AssemblyDefinition preloader, byte[] preloaderHash,
            AssemblyDefinition bepinex, byte[] bepinexHash, out string error)
        {
            error = "loader files are not one exact reviewed BepInEx artifact pair";
            if (preloader == null || bepinex == null || preloaderHash == null ||
                bepinexHash == null || preloader.Modules.Count != 1 ||
                bepinex.Modules.Count != 1) return false;

            Version version = preloader.Name.Version;
            Guid preloaderMvid;
            Guid bepinexMvid;
            string expectedPreloaderHash;
            string expectedBepinexHash;
            if (version == new Version(5, 4, 23, 2))
            {
                preloaderMvid = PreloaderMvid523;
                bepinexMvid = BepInExMvid523;
                expectedPreloaderHash = PreloaderSha256523;
                expectedBepinexHash = BepInExSha256523;
            }
            else if (version == new Version(5, 4, 23, 5))
            {
                preloaderMvid = PreloaderMvid525;
                bepinexMvid = BepInExMvid525;
                expectedPreloaderHash = PreloaderSha256525;
                expectedBepinexHash = BepInExSha256525;
            }
            else if (version == new Version(5, 4, 23, 6))
            {
                preloaderMvid = PreloaderMvid526;
                bepinexMvid = BepInExMvid526;
                expectedPreloaderHash = PreloaderSha256526;
                expectedBepinexHash = BepInExSha256526;
            }
            else return false;

            if (bepinex.Name.Version != version ||
                !string.Equals(preloader.Name.Name, "BepInEx.Preloader",
                    StringComparison.Ordinal) ||
                !string.Equals(bepinex.Name.Name, "BepInEx",
                    StringComparison.Ordinal) ||
                preloader.MainModule.Mvid != preloaderMvid ||
                bepinex.MainModule.Mvid != bepinexMvid ||
                !string.Equals(ToHex(preloaderHash), expectedPreloaderHash,
                    StringComparison.Ordinal) ||
                !string.Equals(ToHex(bepinexHash), expectedBepinexHash,
                    StringComparison.Ordinal) ||
                !HasNeutralUnsignedIdentity(preloader.Name) ||
                !HasNeutralUnsignedIdentity(bepinex.Name) ||
                !HasExactCounterpartReference(preloader, "BepInEx", version, true) ||
                !HasExactCounterpartReference(bepinex, "BepInEx.Preloader",
                    version, false)) return false;

            error = null;
            return true;
        }

        private static bool HasNeutralUnsignedIdentity(AssemblyNameDefinition name)
        {
            return name != null && string.IsNullOrEmpty(name.Culture) &&
                (name.PublicKeyToken ?? Array.Empty<byte>()).Length == 0;
        }

        /// <summary>
        /// Builds the detached expected Cecil view only. This does not create
        /// or admit a runtime receipt; production calls it only after strict
        /// Unity and loader custody, and focused tests use it to inspect the
        /// audited injection recipe without claiming loaded-memory proof.
        /// </summary>
        private static bool TryCaptureMethodImplOptions(
            ModuleDefinition unityModule, Assembly[] loadedAssemblies,
            out NativeBootstrapNativeConstructionMetadataPreflight.Image coreImage,
            out TypeDefinition methodImplOptions,
            out AssemblyNameReference coreReference, out string error)
        {
            coreImage = null;
            methodImplOptions = null;
            coreReference = null;
            error = "the exact loaded CLR core scope for MethodImplOptions is unavailable";
            if (unityModule == null || loadedAssemblies == null) return false;

            int coreReferenceCount = 0;
            for (int index = 0; index < unityModule.AssemblyReferences.Count; index++)
            {
                AssemblyNameReference candidate = unityModule.AssemblyReferences[index];
                if (!string.Equals(candidate.Name, "mscorlib", StringComparison.Ordinal))
                    continue;
                coreReference = candidate;
                coreReferenceCount++;
            }
            if (coreReferenceCount != 1 || coreReference == null ||
                !NativeBootstrapNativeConstructionMetadataPreflight
                    .TryMapCoreReference(coreReference, loadedAssemblies,
                        out Assembly mappedCore) ||
                !ReferenceEquals(mappedCore,
                    typeof(System.Runtime.CompilerServices.MethodImplOptions).Assembly) ||
                !ReferenceEquals(typeof(System.Runtime.CompilerServices.MethodImplOptions).Module,
                    mappedCore.ManifestModule))
            {
                coreReference = null;
                error = "Unity's exact mscorlib reference does not map to the already-loaded MethodImplOptions core assembly";
                return false;
            }

            if (!NativeBootstrapNativeConstructionMetadataPreflight.TryReadImage(
                    mappedCore, out coreImage, out error)) return false;
            methodImplOptions = FindType(coreImage.Definition.MainModule,
                "System.Runtime.CompilerServices.MethodImplOptions");
            if (!HasExactMethodImplOptionsSchema(methodImplOptions,
                    typeof(System.Runtime.CompilerServices.MethodImplOptions)))
            {
                coreImage.Dispose();
                coreImage = null;
                methodImplOptions = null;
                coreReference = null;
                error = "admitted core metadata does not contain the exact MethodImplOptions enum schema";
                return false;
            }
            error = null;
            return true;
        }

        internal static bool HasExactMethodImplOptionsSchema(TypeDefinition definition,
            Type runtimeEnum)
        {
            if (definition == null || runtimeEnum == null ||
                definition.FullName != "System.Runtime.CompilerServices.MethodImplOptions" ||
                !definition.IsEnum || definition.BaseType == null ||
                definition.BaseType.FullName != "System.Enum" ||
                !runtimeEnum.IsEnum || Enum.GetUnderlyingType(runtimeEnum) != typeof(int))
                return false;

            FieldDefinition valueField = null;
            int valueFieldCount = 0;
            for (int index = 0; index < definition.Fields.Count; index++)
            {
                FieldDefinition candidate = definition.Fields[index];
                if (!string.Equals(candidate.Name, "value__", StringComparison.Ordinal))
                    continue;
                valueField = candidate;
                valueFieldCount++;
            }
            if (valueFieldCount != 1 || valueField == null ||
                valueField.FieldType.FullName != "System.Int32" ||
                !valueField.IsPublic || valueField.IsStatic || valueField.IsLiteral ||
                !valueField.IsSpecialName || !valueField.IsRuntimeSpecialName)
                return false;

            FieldInfo[] runtimeValues = runtimeEnum.GetFields(
                BindingFlags.Public | BindingFlags.Static);
            if (definition.Fields.Count != runtimeValues.Length + 1) return false;
            for (int index = 0; index < runtimeValues.Length; index++)
            {
                FieldInfo runtimeField = runtimeValues[index];
                FieldDefinition cecilField = null;
                int matches = 0;
                for (int fieldIndex = 0; fieldIndex < definition.Fields.Count;
                    fieldIndex++)
                {
                    FieldDefinition candidate = definition.Fields[fieldIndex];
                    if (!string.Equals(candidate.Name, runtimeField.Name,
                            StringComparison.Ordinal)) continue;
                    cecilField = candidate;
                    matches++;
                }
                if (matches != 1 || cecilField == null || !cecilField.IsStatic ||
                    !cecilField.IsLiteral ||
                    cecilField.FieldType.FullName != definition.FullName ||
                    !cecilField.HasConstant || !(cecilField.Constant is int cecilValue) ||
                    !(runtimeField.GetRawConstantValue() is int runtimeValue) ||
                    cecilValue != runtimeValue)
                    return false;
            }
            return true;
        }

        internal static bool TryBuildProjectedView(byte[] rawBytes,
            ModuleDefinition rawModule, MethodDefinition getLogEvents,
            MethodDefinition initialize, MethodDefinition start,
            TypeDefinition methodImplOptions,
            AssemblyNameReference coreReference,
            out AssemblyDefinition projectedDefinition,
            out MemoryStream projectedStream, out MethodMapping[] mappings,
            out FieldMapping[] fieldMappings, out string error)
        {
            return TryBuildProjectedView(rawBytes, rawModule, getLogEvents,
                initialize, start, null, null, null, methodImplOptions,
                coreReference, out projectedDefinition, out projectedStream,
                out mappings, out fieldMappings, out error);
        }

        internal static bool TryBuildProjectedView(byte[] rawBytes,
            ModuleDefinition rawModule, MethodDefinition getLogEvents,
            MethodDefinition initialize, MethodDefinition start,
            MethodBase getLogEventsRuntime, MethodBase initializeRuntime,
            MethodBase startRuntime, TypeDefinition methodImplOptions,
            AssemblyNameReference coreReference,
            out AssemblyDefinition projectedDefinition,
            out MemoryStream projectedStream, out MethodMapping[] mappings,
            out FieldMapping[] fieldMappings, out string error)
        {
            projectedDefinition = null;
            projectedStream = null;
            mappings = null;
            fieldMappings = null;
            error = "raw Unity metadata could not be projected safely";
            if (rawBytes == null || rawBytes.Length == 0 || rawModule == null ||
                getLogEvents == null || initialize == null || start == null ||
                coreReference == null || methodImplOptions == null ||
                !HasExactMethodImplOptionsSchema(methodImplOptions,
                    typeof(System.Runtime.CompilerServices.MethodImplOptions)))
                return false;

            AssemblyDefinition working = null;
            MemoryStream workingStream = null;
            var resolver = new NoResolveAssemblyResolver();
            var localResolver = new LocalModuleMetadataResolver(methodImplOptions,
                coreReference);
            try
            {
                workingStream = new MemoryStream(rawBytes, false);
                working = AssemblyDefinition.ReadAssembly(workingStream,
                    new ReaderParameters
                    {
                        AssemblyResolver = resolver,
                        MetadataResolver = localResolver,
                        InMemory = true,
                        ReadSymbols = false,
                        ReadingMode = ReadingMode.Deferred,
                    });
                if (working.Modules.Count != 1 ||
                    working.MainModule.Mvid != rawModule.Mvid ||
                    !string.Equals(working.MainModule.Name, rawModule.Name,
                        StringComparison.Ordinal))
                {
                    error = "projection source bytes disagree with the admitted raw Unity module";
                    return false;
                }
                localResolver.Attach(working.MainModule);
                // Cecil's writer asks whether enum-typed constants need their
                // underlying primitive encoding. Resolve only TypeDefs already
                // present in this admitted Unity module, plus the one exact
                // core enum used to encode existing constants; never resolve
                // an external assembly or dependency.
                if (!TryInjectApplicationInitializer(working.MainModule,
                        getLogEvents, initialize, start, getLogEventsRuntime,
                        initializeRuntime, startRuntime, out error)) return false;

                projectedStream = new MemoryStream();
                working.Write(projectedStream);
                if (localResolver.ExternalScopeRequests != 0 ||
                    localResolver.UnsupportedTypeSpecRequests != 0)
                {
                    error = "Unity projection requested non-local or unsupported metadata resolution";
                    return false;
                }
                byte[] projectedBytes = projectedStream.ToArray();
                projectedStream.Dispose();
                projectedStream = new MemoryStream(projectedBytes, false);
                var projectedLocalResolver = new LocalModuleMetadataResolver(
                    methodImplOptions, coreReference);
                projectedDefinition = AssemblyDefinition.ReadAssembly(
                    projectedStream, new ReaderParameters
                    {
                        AssemblyResolver = resolver,
                        MetadataResolver = projectedLocalResolver,
                        InMemory = true,
                        ReadSymbols = false,
                        ReadingMode = ReadingMode.Deferred,
                    });
                projectedLocalResolver.Attach(projectedDefinition.MainModule);
                if (projectedDefinition.Modules.Count != 1)
                {
                    error = "projected Unity module count changed: expected 1, actual " +
                        projectedDefinition.Modules.Count;
                    return false;
                }
                if (projectedDefinition.MainModule.Mvid != rawModule.Mvid)
                {
                    error = "projected Unity MVID changed: expected " + rawModule.Mvid +
                        ", actual " + projectedDefinition.MainModule.Mvid;
                    return false;
                }
                if (!string.Equals(projectedDefinition.MainModule.Name,
                        rawModule.Name, StringComparison.Ordinal))
                {
                    error = "projected Unity module name changed: expected '" +
                        rawModule.Name + "', actual '" + projectedDefinition.MainModule.Name + "'";
                    return false;
                }
                if (!TryValidateProjectedEntrypoint(projectedDefinition.MainModule,
                        getLogEvents, initialize, start, out error)) return false;
                if (!TryBuildWatchedMappings(rawModule,
                        projectedDefinition.MainModule, out mappings,
                        out fieldMappings, out error)) return false;
                error = null;
                return true;
            }
            catch (Exception exception)
            {
                error = "detached Unity projection failed safely: " +
                    exception.GetType().FullName + ": " + exception.Message;
                return false;
            }
            finally
            {
                working?.Dispose();
                workingStream?.Dispose();
                resolver.Dispose();
                if (projectedDefinition != null && error != null)
                {
                    projectedDefinition.Dispose();
                    projectedDefinition = null;
                }
                if (projectedStream != null && error != null)
                {
                    projectedStream.Dispose();
                    projectedStream = null;
                }
                if (error != null)
                {
                    mappings = null;
                    fieldMappings = null;
                }
            }
        }

        private static bool TryCaptureFile(string path, string expectedHash,
            out byte[] bytes, out byte[] hash, out long length,
            out DateTime lastWriteUtc, out string error)
        {
            return TryReadPinnedFile(path, expectedHash, out bytes, out hash,
                out length, out lastWriteUtc, out error);
        }

        internal static bool TryReadPinnedFile(string path, string expectedHash,
            out byte[] bytes, out byte[] hash, out long length,
            out DateTime lastWriteUtc, out string error)
        {
            bytes = null;
            hash = null;
            length = 0;
            lastWriteUtc = default(DateTime);
            error = "pinned backing file could not be read or matched";
            try
            {
                using (var stream = new FileStream(path, FileMode.Open,
                           FileAccess.Read, FileShare.Read))
                {
                    length = stream.Length;
                    if (length <= 0 || length > MaximumImageBytes) return false;
                    bytes = new byte[checked((int)length)];
                    int offset = 0;
                    while (offset < bytes.Length)
                    {
                        int read = stream.Read(bytes, offset, bytes.Length - offset);
                        if (read <= 0) return false;
                        offset += read;
                    }
                    if (stream.ReadByte() != -1 || stream.Length != length) return false;
                }
                var info = new FileInfo(path);
                info.Refresh();
                if (!info.Exists || info.Length != length) return false;
                lastWriteUtc = info.LastWriteTimeUtc;
                using (SHA256 sha = SHA256.Create()) hash = sha.ComputeHash(bytes);
                if (expectedHash != null && !string.Equals(ToHex(hash), expectedHash,
                        StringComparison.OrdinalIgnoreCase)) return false;
                error = null;
                return true;
            }
            catch (Exception exception)
            {
                error = "pinned backing file could not be inspected: " +
                    exception.GetType().FullName;
                return false;
            }
        }

        internal static bool IsCapturedFileCurrent(string path, long expectedLength,
            DateTime expectedLastWriteUtc, byte[] expectedHash)
        {
            return IsCapturedFileCurrent(path, expectedLength,
                expectedLastWriteUtc, expectedHash, null);
        }

        internal static bool IsCapturedFileCurrent(string path, long expectedLength,
            DateTime expectedLastWriteUtc, byte[] expectedHash,
            NativeBootstrapBackingContentSnapshot backingContent)
        {
            if (string.IsNullOrEmpty(path) || expectedLength <= 0 ||
                expectedHash == null) return false;
            if (backingContent != null)
                return backingContent.IsFileCurrent(path, expectedLength,
                    expectedLastWriteUtc, expectedHash);
            try
            {
                var before = new FileInfo(path);
                before.Refresh();
                if (!before.Exists || before.Length != expectedLength ||
                    before.LastWriteTimeUtc != expectedLastWriteUtc) return false;

                byte[] currentHash;
                using (var stream = new FileStream(path, FileMode.Open,
                           FileAccess.Read, FileShare.Read))
                {
                    if (stream.Length != expectedLength ||
                        !NativeBootstrapNativeConstructionImageAdmissionReceipt
                            .TryComputeHashOfExactLength(stream, expectedLength,
                                out currentHash)) return false;
                }

                var after = new FileInfo(path);
                after.Refresh();
                return after.Exists && after.Length == expectedLength &&
                    after.LastWriteTimeUtc == expectedLastWriteUtc &&
                    BytesEqual(expectedHash, currentHash);
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool HasExactUnityIdentity(AssemblyName identity)
        {
            return identity != null && identity.Name == "UnityEngine.CoreModule" &&
                identity.Version == new Version(0, 0, 0, 0) &&
                string.IsNullOrEmpty(identity.CultureName) &&
                identity.ContentType == AssemblyContentType.Default &&
                (identity.Flags & AssemblyNameFlags.Retargetable) == 0 &&
                (identity.GetPublicKeyToken() ?? Array.Empty<byte>()).Length == 0;
        }

        private static bool HasExactUnityDefinition(AssemblyDefinition definition,
            AssemblyName runtimeIdentity, Module runtimeModule, out string error)
        {
            if (definition == null)
            {
                error = "assembly definition is missing";
                return false;
            }
            if (definition.Modules.Count != 1)
            {
                error = "module count expected 1, actual " + definition.Modules.Count;
                return false;
            }
            if (definition.MainModule == null)
            {
                error = "main module is missing";
                return false;
            }
            if (definition.MainModule.Mvid != runtimeModule.ModuleVersionId)
            {
                error = "module MVID expected " + runtimeModule.ModuleVersionId +
                    ", actual " + definition.MainModule.Mvid;
                return false;
            }
            if (!string.Equals(definition.MainModule.Name, runtimeModule.ScopeName,
                    StringComparison.Ordinal))
            {
                error = "module name expected '" + runtimeModule.ScopeName +
                    "', actual '" + definition.MainModule.Name + "'";
                return false;
            }
            if (!string.Equals(definition.Name.Name, runtimeIdentity.Name,
                    StringComparison.Ordinal))
            {
                error = "assembly name expected '" + runtimeIdentity.Name +
                    "', actual '" + definition.Name.Name + "'";
                return false;
            }
            if (!Equals(definition.Name.Version, runtimeIdentity.Version))
            {
                error = "assembly version expected " + runtimeIdentity.Version +
                    ", actual " + definition.Name.Version;
                return false;
            }
            if (!string.IsNullOrEmpty(definition.Name.Culture))
            {
                error = "assembly culture expected empty, actual '" +
                    definition.Name.Culture + "'";
                return false;
            }
            byte[] publicKeyToken = definition.Name.PublicKeyToken ?? Array.Empty<byte>();
            if (publicKeyToken.Length != 0)
            {
                error = "assembly public key token expected empty, actual " +
                    BitConverter.ToString(publicKeyToken).Replace("-", string.Empty);
                return false;
            }
            error = string.Empty;
            return true;
        }

        private static bool TryInjectApplicationInitializer(ModuleDefinition module,
            MethodDefinition getLogEvents, MethodDefinition initialize,
            MethodDefinition start, MethodBase getLogEventsRuntime,
            MethodBase initializeRuntime, MethodBase startRuntime,
            out string error)
        {
            error = "raw Unity Application initializer does not match the reviewed loader target";
            TypeDefinition application = FindType(module, "UnityEngine.Application");
            if (application == null) return false;
            for (int index = 0; index < application.Methods.Count; index++)
                if (application.Methods[index].Name == ".cctor") return false;

            // BepInEx imports Initialize and Start before constructing the
            // method, then imports typeof(void), and imports get_LogEvents as
            // the first call operand. Preserve this order for Cecil's token
            // table, but never infer raw/projected token offsets.
            MethodReference initializeReference = initializeRuntime == null
                ? module.ImportReference(initialize)
                : module.ImportReference(initializeRuntime);
            MethodReference startReference = startRuntime == null
                ? module.ImportReference(start)
                : module.ImportReference(startRuntime);
            TypeReference voidReference = module.ImportReference(typeof(void));
            MethodReference logEventsReference = getLogEventsRuntime == null
                ? module.ImportReference(getLogEvents)
                : module.ImportReference(getLogEventsRuntime);

            // The audited injection assigns maxstack 3 before writing. The
            // Mono.Cecil serializer normalizes that in the reparsed image;
            // receipt validation binds to the reparsed value, not this input.
            var initializer = new MethodDefinition(".cctor",
                CecilMethodAttributes.Private | CecilMethodAttributes.Static |
                CecilMethodAttributes.HideBySig | CecilMethodAttributes.SpecialName |
                CecilMethodAttributes.RTSpecialName, voidReference);
            initializer.Body = new CecilMethodBody(initializer) { MaxStackSize = 3,
                InitLocals = false };
            ILProcessor il = initializer.Body.GetILProcessor();
            il.Append(il.Create(OpCodes.Ldnull));
            il.Append(il.Create(OpCodes.Ldc_I4_0));
            il.Append(il.Create(OpCodes.Call, logEventsReference));
            il.Append(il.Create(OpCodes.Call, initializeReference));
            il.Append(il.Create(OpCodes.Call, startReference));
            il.Append(il.Create(OpCodes.Ret));
            application.Methods.Add(initializer);
            error = null;
            return true;
        }

        internal static bool TryValidateProjectedEntrypoint(ModuleDefinition module,
            MethodDefinition getLogEvents, MethodDefinition initialize,
            MethodDefinition start, out string error)
        {
            error = "reparsed Unity Application initializer does not match the exact loader projection";
            TypeDefinition application = FindType(module, "UnityEngine.Application");
            MethodDefinition initializer = null;
            if (application == null) return false;
            for (int index = 0; index < application.Methods.Count; index++)
            {
                MethodDefinition candidate = application.Methods[index];
                if (candidate.Name != ".cctor") continue;
                if (initializer != null) return false;
                initializer = candidate;
            }
            if (initializer == null || !initializer.IsPrivate ||
                !initializer.IsStatic || !initializer.IsSpecialName ||
                !initializer.IsRuntimeSpecialName || initializer.HasParameters ||
                initializer.ReturnType.FullName != "System.Void")
            {
                error = "reparsed Unity Application initializer metadata does not match the exact private static void stub";
                return false;
            }
            if (!initializer.HasBody || initializer.Body.MaxStackSize <= 0 ||
                initializer.Body.InitLocals || initializer.Body.Variables.Count != 0 ||
                initializer.Body.ExceptionHandlers.Count != 0 ||
                initializer.Body.Instructions.Count != 6)
            {
                error = "reparsed Unity Application initializer body shape does not match the audited loader injection (maxstack=" +
                    (initializer.HasBody ? initializer.Body.MaxStackSize : -1) +
                    ", initlocals=" + (initializer.HasBody && initializer.Body.InitLocals) +
                    ", locals=" + (initializer.HasBody ? initializer.Body.Variables.Count : -1) +
                    ", handlers=" + (initializer.HasBody ? initializer.Body.ExceptionHandlers.Count : -1) +
                    ", instructions=" + (initializer.HasBody ? initializer.Body.Instructions.Count : -1) + ")";
                return false;
            }

            Instruction[] instructions = new Instruction[6];
            initializer.Body.Instructions.CopyTo(instructions, 0);
            if (instructions[0].OpCode != OpCodes.Ldnull ||
                instructions[0].Operand != null ||
                instructions[1].OpCode != OpCodes.Ldc_I4_0 ||
                Convert.ToInt32(instructions[1].Operand, CultureInfo.InvariantCulture) != 0 ||
                instructions[5].OpCode != OpCodes.Ret ||
                instructions[5].Operand != null)
                return false;
            if (!MatchesCall(instructions[2], getLogEvents) ||
                !MatchesCall(instructions[3], initialize) ||
                !MatchesCall(instructions[4], start))
            {
                error = "reparsed Unity initializer contains a call that does not match the pinned loader member and signature";
                return false;
            }
            error = null;
            return true;
        }

        internal static bool TryValidateRuntimeInjectedInitializer(
            ModuleDefinition projected, Type runtimeApplication,
            byte[] projectedImage, MethodDefinition getLogEvents,
            MethodDefinition initialize, MethodDefinition start,
            out MethodBase runtimeInitializer, out string error)
        {
            runtimeInitializer = null;
            error = "loaded Unity Application initializer does not match the exact loader projection";
            if (projected == null || runtimeApplication == null ||
                runtimeApplication.FullName != "UnityEngine.Application" ||
                projected.Assembly == null || runtimeApplication.Assembly == null ||
                !ReferenceEquals(runtimeApplication.Module,
                    runtimeApplication.Assembly.ManifestModule) ||
                runtimeApplication.Module.ModuleVersionId != projected.Mvid ||
                !string.Equals(runtimeApplication.Module.ScopeName, projected.Name,
                    StringComparison.Ordinal) ||
                !string.Equals(runtimeApplication.Assembly.GetName().Name,
                    projected.Assembly.Name.Name, StringComparison.Ordinal) ||
                !Equals(runtimeApplication.Assembly.GetName().Version,
                    projected.Assembly.Name.Version) ||
                !TryValidateProjectedEntrypoint(projected, getLogEvents,
                    initialize, start, out _)) return false;

            TypeDefinition application = FindType(projected,
                "UnityEngine.Application");
            MethodDefinition initializer = null;
            int definitionCount = 0;
            for (int index = 0; index < application.Methods.Count; index++)
            {
                MethodDefinition candidate = application.Methods[index];
                if (candidate.Name != ".cctor") continue;
                initializer = candidate;
                definitionCount++;
            }
            ConstructorInfo runtimeCctor = runtimeApplication.TypeInitializer;
            const CecilMethodAttributes expectedAttributes =
                CecilMethodAttributes.Private | CecilMethodAttributes.Static |
                CecilMethodAttributes.HideBySig | CecilMethodAttributes.SpecialName |
                CecilMethodAttributes.RTSpecialName;
            if (definitionCount != 1 || initializer == null ||
                initializer.Attributes != expectedAttributes ||
                initializer.ImplAttributes != (Mono.Cecil.MethodImplAttributes.IL |
                    Mono.Cecil.MethodImplAttributes.Managed) ||
                runtimeCctor == null ||
                !ReferenceEquals(runtimeCctor.DeclaringType, runtimeApplication) ||
                runtimeCctor.MetadataToken != initializer.MetadataToken.ToInt32() ||
                (int)runtimeCctor.Attributes != (int)initializer.Attributes ||
                (int)runtimeCctor.GetMethodImplementationFlags() !=
                    (int)initializer.ImplAttributes ||
                !MethodAttributesMatch(initializer, runtimeCctor) ||
                !TryCompareRuntimeMethodBody(initializer, runtimeCctor,
                    projectedImage, out error)) return false;

            runtimeInitializer = runtimeCctor;
            error = null;
            return true;
        }

        private static bool MatchesCall(Instruction instruction,
            MethodDefinition expected)
        {
            if (instruction == null || instruction.OpCode != OpCodes.Call ||
                !(instruction.Operand is MethodReference actual)) return false;
            AssemblyNameDefinition expectedAssembly = expected?.Module?.Assembly?.Name;
            return expectedAssembly != null &&
                actual.DeclaringType.Scope is AssemblyNameReference actualAssembly &&
                NativeBootstrapNativeConstructionMetadataPreflight.SameIdentity(
                    actualAssembly, expectedAssembly) &&
                string.Equals(MethodReferenceKey(actual), MethodReferenceKey(expected),
                    StringComparison.Ordinal);
        }

        private static bool TryBuildWatchedMappings(ModuleDefinition raw,
            ModuleDefinition projected, out MethodMapping[] mappings,
            out FieldMapping[] fieldMappings, out string error)
        {
            mappings = null;
            fieldMappings = null;
            error = "finite watched Unity metadata changed outside Application::.cctor";
            var collected = new List<MethodMapping>();
            var collectedFields = new List<FieldMapping>();
            for (int typeIndex = 0; typeIndex < WatchedTypes.Length; typeIndex++)
            {
                TypeDefinition rawType = FindType(raw, WatchedTypes[typeIndex]);
                TypeDefinition projectedType = FindType(projected, WatchedTypes[typeIndex]);
                if (rawType == null || projectedType == null ||
                    rawType.Attributes != projectedType.Attributes ||
                    TypeKey(rawType.BaseType) != TypeKey(projectedType.BaseType) ||
                    !SameInterfaces(rawType, projectedType) ||
                    !TryMapFields(rawType, projectedType, collectedFields) ||
                    !TryMapMethods(rawType, projectedType, collected))
                    return false;
            }

            TypeDefinition application = FindType(projected, "UnityEngine.Application");
            if (!TryFindMethod(application, ".cctor", "System.Void",
                    Array.Empty<string>(), true, out MethodDefinition cctor)) return false;

            var allowedFieldOperands = CollectReviewedFieldOperands(raw);
            for (int index = 0; index < collectedFields.Count; index++)
                collectedFields[index].FallbackReviewed =
                    allowedFieldOperands.Contains(collectedFields[index].Key);

            mappings = collected.ToArray();
            fieldMappings = collectedFields.ToArray();
            error = null;
            return true;
        }

        private static bool TryMapFields(TypeDefinition raw, TypeDefinition projected,
            List<FieldMapping> mappings)
        {
            if (raw.Fields.Count != projected.Fields.Count) return false;
            for (int index = 0; index < raw.Fields.Count; index++)
            {
                FieldDefinition source = raw.Fields[index];
                int matches = 0;
                for (int candidateIndex = 0; candidateIndex < projected.Fields.Count;
                    candidateIndex++)
                {
                    FieldDefinition candidate = projected.Fields[candidateIndex];
                    if (FieldKey(candidate) == FieldKey(source) &&
                        candidate.Attributes == source.Attributes)
                    {
                        mappings.Add(new FieldMapping(source.MetadataToken.ToInt32(),
                            candidate.MetadataToken.ToInt32(), FieldKey(source),
                            HasCustomModifiers(candidate.FieldType), false));
                        matches++;
                    }
                }
                if (matches != 1) return false;
            }
            return true;
        }

        private static HashSet<string> CollectReviewedFieldOperands(
            ModuleDefinition module)
        {
            var fields = new HashSet<string>(StringComparer.Ordinal);
            for (int typeIndex = 0; typeIndex < WatchedTypes.Length; typeIndex++)
            {
                TypeDefinition type = FindType(module, WatchedTypes[typeIndex]);
                if (type == null) continue;
                for (int methodIndex = 0; methodIndex < type.Methods.Count; methodIndex++)
                {
                    MethodDefinition method = type.Methods[methodIndex];
                    if (!IsReviewedBody(method) || !method.HasBody) continue;
                    for (int instructionIndex = 0;
                        instructionIndex < method.Body.Instructions.Count;
                        instructionIndex++)
                    {
                        if (method.Body.Instructions[instructionIndex].Operand is
                            FieldReference field)
                            fields.Add(FieldKey(field));
                    }
                }
            }
            return fields;
        }

        private static bool TryMapMethods(TypeDefinition raw, TypeDefinition projected,
            List<MethodMapping> mappings)
        {
            int expectedProjectedCount = raw.Methods.Count +
                (raw.FullName == "UnityEngine.Application" ? 1 : 0);
            if (projected.Methods.Count != expectedProjectedCount) return false;
            for (int index = 0; index < raw.Methods.Count; index++)
            {
                MethodDefinition source = raw.Methods[index];
                string key = MethodKey(source);
                MethodDefinition target = null;
                int matches = 0;
                for (int candidateIndex = 0; candidateIndex < projected.Methods.Count;
                    candidateIndex++)
                {
                    MethodDefinition candidate = projected.Methods[candidateIndex];
                    if (!string.Equals(MethodKey(candidate), key,
                            StringComparison.Ordinal)) continue;
                    target = candidate;
                    matches++;
                }
                if (matches != 1 || target == null ||
                    source.Attributes != target.Attributes ||
                    source.ImplAttributes != target.ImplAttributes ||
                    source.MethodReturnType.Attributes !=
                        target.MethodReturnType.Attributes ||
                    source.Parameters.Count != target.Parameters.Count ||
                    !TryCompareParameters(source, target) ||
                    !TryCompareMethodBodyWhenReviewed(source, target)) return false;
                bool fallback = IsReviewedFallbackMember(key);
                mappings.Add(new MethodMapping(source.MetadataToken.ToInt32(),
                    target.MetadataToken.ToInt32(), key,
                    (int)target.MethodReturnType.Attributes,
                    HasCustomModifiers(target.MethodReturnType.ReturnType) ||
                    HasCustomModifiers(target.Parameters), fallback));
            }
            return true;
        }

        private static bool TryCompareParameters(MethodDefinition source,
            MethodDefinition target)
        {
            for (int index = 0; index < source.Parameters.Count; index++)
            {
                ParameterDefinition left = source.Parameters[index];
                ParameterDefinition right = target.Parameters[index];
                if (left.Attributes != right.Attributes ||
                    TypeKey(left.ParameterType) != TypeKey(right.ParameterType))
                    return false;
            }
            return true;
        }

        private static bool TryCompareMethodBodyWhenReviewed(MethodDefinition raw,
            MethodDefinition projected)
        {
            if (!IsReviewedBody(raw)) return true;
            return raw.HasBody == projected.HasBody && raw.HasBody &&
                BodyKey(raw) == BodyKey(projected);
        }

        private static bool IsReviewedBody(MethodDefinition method)
        {
            return method != null && IsReviewedRoleKey(MethodKey(method));
        }

        private static bool IsReviewedRoleKey(string key)
        {
            return key == "UnityEngine.Object::.cctor|System.Void||static|0" ||
                key == "UnityEngine.Object::op_Implicit|System.Boolean|UnityEngine.Object|static|0" ||
                key == "UnityEngine.Object::CompareBaseObjects|System.Boolean|UnityEngine.Object,UnityEngine.Object|static|0" ||
                key == "UnityEngine.Object::IsNativeObjectAlive|System.Boolean|UnityEngine.Object|static|0" ||
                key == "UnityEngine.Object::GetCachedPtr|System.IntPtr||instance|0" ||
                key == "UnityEngine.Vector2::.ctor|System.Void|System.Single,System.Single|instance|0" ||
                key == "UnityEngine.Vector2::Equals|System.Boolean|UnityEngine.Vector2|instance|0" ||
                key == "UnityEngine.Vector2::get_zero|UnityEngine.Vector2||static|0" ||
                key == "UnityEngine.Vector2::.cctor|System.Void||static|0" ||
                key == "UnityEngine.Vector3::.ctor|System.Void|System.Single,System.Single,System.Single|instance|0" ||
                key == "UnityEngine.Vector3::Equals|System.Boolean|UnityEngine.Vector3|instance|0" ||
                key == "UnityEngine.Vector3::get_zero|UnityEngine.Vector3||static|0" ||
                key == "UnityEngine.Vector3::.cctor|System.Void||static|0" ||
                key == "UnityEngine.Quaternion::.ctor|System.Void|System.Single,System.Single,System.Single,System.Single|instance|0" ||
                key == "UnityEngine.Quaternion::get_identity|UnityEngine.Quaternion||static|0" ||
                key == "UnityEngine.Quaternion::Equals|System.Boolean|UnityEngine.Quaternion|instance|0" ||
                key == "UnityEngine.Quaternion::.cctor|System.Void||static|0" ||
                key == "UnityEngine.Mathf::Clamp01|System.Single|System.Single|static|0";
        }

        private static string BodyKey(MethodDefinition method)
        {
            if (!method.HasBody) return "<no-body>";
            CecilMethodBody body = method.Body;
            var output = new StringBuilder();
            output.Append("max=").Append(body.MaxStackSize.ToString(
                CultureInfo.InvariantCulture)).Append(";init=")
                .Append(body.InitLocals ? "1" : "0");
            for (int index = 0; index < body.Variables.Count; index++)
                output.Append(";local=").Append(TypeKey(body.Variables[index].VariableType));
            var offsets = new Dictionary<Instruction, int>();
            for (int index = 0; index < body.Instructions.Count; index++)
                offsets[body.Instructions[index]] = index;
            for (int index = 0; index < body.Instructions.Count; index++)
            {
                Instruction instruction = body.Instructions[index];
                output.Append(";il=").Append(instruction.OpCode.Code.ToString())
                    .Append(':').Append(OperandKey(instruction.Operand, offsets));
            }
            for (int index = 0; index < body.ExceptionHandlers.Count; index++)
            {
                ExceptionHandler handler = body.ExceptionHandlers[index];
                output.Append(";eh=").Append(handler.HandlerType.ToString())
                    .Append(':').Append(TypeKey(handler.CatchType))
                    .Append(':').Append(InstructionIndex(handler.TryStart, offsets))
                    .Append(':').Append(InstructionIndex(handler.TryEnd, offsets))
                    .Append(':').Append(InstructionIndex(handler.HandlerStart, offsets))
                    .Append(':').Append(InstructionIndex(handler.HandlerEnd, offsets))
                    .Append(':').Append(InstructionIndex(handler.FilterStart, offsets));
            }
            return output.ToString();
        }

        private static string OperandKey(object operand,
            Dictionary<Instruction, int> offsets)
        {
            if (operand == null) return "-";
            if (operand is Instruction target) return "br:" + InstructionIndex(target, offsets);
            if (operand is Instruction[] targets)
            {
                var result = new StringBuilder("brs:");
                for (int index = 0; index < targets.Length; index++)
                {
                    if (index != 0) result.Append(',');
                    result.Append(InstructionIndex(targets[index], offsets));
                }
                return result.ToString();
            }
            if (operand is MethodReference method) return "method:" + MethodReferenceKey(method);
            if (operand is FieldReference field) return "field:" + field.DeclaringType.FullName +
                "::" + field.Name + ":" + TypeKey(field.FieldType);
            if (operand is TypeReference type) return "type:" + TypeKey(type);
            if (operand is CallSite site) return "callsite:" + TypeKey(site.ReturnType) +
                ":" + string.Join(",", GetParameterKeys(site.Parameters));
            if (operand is string text) return "str:" + Convert.ToBase64String(
                Encoding.UTF8.GetBytes(text));
            if (operand is float single) return "f:" + BitConverter.ToInt32(
                BitConverter.GetBytes(single), 0).ToString("X8", CultureInfo.InvariantCulture);
            if (operand is double dbl) return "d:" + BitConverter.ToInt64(
                BitConverter.GetBytes(dbl), 0).ToString("X16", CultureInfo.InvariantCulture);
            if (operand is IFormattable formattable)
                return operand.GetType().FullName + ":" + formattable.ToString(
                    null, CultureInfo.InvariantCulture);
            return operand.GetType().FullName;
        }

        private static string InstructionIndex(Instruction instruction,
            Dictionary<Instruction, int> offsets)
        {
            return instruction == null ? "end" : offsets.TryGetValue(instruction,
                out int index) ? index.ToString(CultureInfo.InvariantCulture) : "?";
        }

        private static bool TryValidateRuntimeWatchedSurface(ModuleDefinition projected,
            Assembly unityAssembly, byte[] projectedImage,
            MethodMapping[] methodMappings, MethodDefinition getLogEvents,
            MethodDefinition initialize, MethodDefinition start, out string error)
        {
            error = "loaded Unity watched metadata does not match the projection";
            for (int typeIndex = 0; typeIndex < WatchedTypes.Length; typeIndex++)
            {
                string typeName = WatchedTypes[typeIndex];
                TypeDefinition definition = FindType(projected, typeName);
                Type runtimeType = unityAssembly.GetType(typeName, false, false);
                if (definition == null)
                {
                    error = "projected watched Unity type is missing: " + typeName;
                    return false;
                }
                if (runtimeType == null)
                {
                    error = "loaded Unity watched type is missing: " + typeName;
                    return false;
                }
                if (!ReferenceEquals(runtimeType.Assembly, unityAssembly))
                {
                    error = "loaded Unity watched type resolved from a foreign assembly: " +
                        typeName;
                    return false;
                }
                if (!ReferenceEquals(runtimeType.Module, unityAssembly.ManifestModule))
                {
                    error = "loaded Unity watched type resolved from a foreign module: " +
                        typeName;
                    return false;
                }
                if ((int)runtimeType.Attributes != (int)definition.Attributes)
                {
                    error = "loaded Unity watched type attributes differ for " + typeName +
                        ": expected " + (int)definition.Attributes + ", actual " +
                        (int)runtimeType.Attributes;
                    return false;
                }
                string runtimeBaseTypeKey = RuntimeTypeKey(runtimeType.BaseType);
                string projectedBaseTypeKey = TypeKey(definition.BaseType);
                if (runtimeBaseTypeKey != projectedBaseTypeKey)
                {
                    error = "loaded Unity watched base type differs for " + typeName +
                        ": expected '" + projectedBaseTypeKey + "', actual '" +
                        runtimeBaseTypeKey + "'";
                    return false;
                }

                FieldInfo[] runtimeFields = runtimeType.GetFields(
                    BindingFlags.Public | BindingFlags.NonPublic |
                    BindingFlags.Instance | BindingFlags.Static |
                    BindingFlags.DeclaredOnly);
                if (runtimeFields.Length != definition.Fields.Count)
                {
                    error = "loaded Unity watched field count differs for " + typeName +
                        ": expected " + definition.Fields.Count + ", actual " +
                        runtimeFields.Length;
                    return false;
                }
                for (int fieldIndex = 0; fieldIndex < definition.Fields.Count; fieldIndex++)
                {
                    FieldDefinition field = definition.Fields[fieldIndex];
                    int matches = 0;
                    for (int runtimeIndex = 0; runtimeIndex < runtimeFields.Length;
                        runtimeIndex++)
                    {
                        FieldInfo runtimeField = runtimeFields[runtimeIndex];
                        if (runtimeField.Name == field.Name &&
                            (int)runtimeField.Attributes == (int)field.Attributes &&
                            RuntimeWatchedFieldTypeMatches(runtimeField,
                                field.FieldType) &&
                            runtimeField.MetadataToken == field.MetadataToken.ToInt32())
                            matches++;
                    }
                    if (matches != 1)
                    {
                        error = "loaded Unity watched field metadata differs for " + typeName +
                            "." + field.Name + ": expected one exact name/attributes/type/token " +
                            "match (token=0x" + field.MetadataToken.ToInt32().ToString("X8",
                                CultureInfo.InvariantCulture) + ", attributes=0x" +
                            ((int)field.Attributes).ToString("X8", CultureInfo.InvariantCulture) +
                            ", type=" + TypeKey(field.FieldType) + "), actual matches=" + matches;
                        return false;
                    }
                }

                if (string.Equals(typeName, "UnityEngine.Application",
                        StringComparison.Ordinal) &&
                    !TryValidateRuntimeInjectedInitializer(projected, runtimeType,
                        projectedImage, getLogEvents, initialize, start,
                        out _, out error))
                {
                    if (string.IsNullOrEmpty(error))
                        error = "loaded Unity Application initializer validation failed without detail";
                    return false;
                }

                MethodBase[] runtimeMethods = GetDeclaredMethods(runtimeType);
                if (runtimeMethods.Length != definition.Methods.Count)
                {
                    error = "loaded Unity watched method count differs for " + typeName +
                        ": expected " + definition.Methods.Count + ", actual " +
                        runtimeMethods.Length;
                    return false;
                }
                for (int methodIndex = 0; methodIndex < definition.Methods.Count;
                    methodIndex++)
                {
                    MethodDefinition method = definition.Methods[methodIndex];
                    string key = MethodKey(method);
                    MethodMapping mappedMethod = FindUniqueProjectedMethodMapping(
                        methodMappings, method);
                    bool injectedInitializer = string.Equals(typeName,
                            "UnityEngine.Application", StringComparison.Ordinal) &&
                        string.Equals(method.Name, ".cctor", StringComparison.Ordinal);
                    if ((injectedInitializer && mappedMethod != null) ||
                        (!injectedInitializer && mappedMethod == null))
                    {
                        error = "projected method mapping expectation failed for " + typeName +
                            " " + key + ": injected initializer expected no mapping, other " +
                            "watched methods expected one unique mapping";
                        return false;
                    }
                    int matches = 0;
                    MethodBase matchedRuntimeMethod = null;
                    for (int runtimeIndex = 0; runtimeIndex < runtimeMethods.Length;
                        runtimeIndex++)
                    {
                        MethodBase runtimeMethod = runtimeMethods[runtimeIndex];
                        if (!string.Equals(MethodKey(runtimeMethod), key,
                                StringComparison.Ordinal) ||
                            runtimeMethod.MetadataToken != method.MetadataToken.ToInt32() ||
                            (int)runtimeMethod.Attributes != (int)method.Attributes ||
                            (int)runtimeMethod.GetMethodImplementationFlags() !=
                                (int)method.ImplAttributes ||
                            !MethodAttributesMatch(method, runtimeMethod,
                                mappedMethod)) continue;
                        matches++;
                        matchedRuntimeMethod = runtimeMethod;
                    }
                    if (matches != 1)
                    {
                        error = "loaded Unity watched method metadata differs for " + typeName +
                            " " + key + " (expected key=" + key + ", token=0x" +
                            method.MetadataToken.ToInt32().ToString("X8",
                                CultureInfo.InvariantCulture) + ", attributes=0x" +
                            ((int)method.Attributes).ToString("X8", CultureInfo.InvariantCulture) +
                            ", impl=0x" + ((int)method.ImplAttributes).ToString("X8",
                                CultureInfo.InvariantCulture) + "), actual matches=" + matches;
                        return false;
                    }
                    if (IsReviewedBody(method) &&
                        !TryCompareRuntimeMethodBody(method, matchedRuntimeMethod,
                            projectedImage, out error))
                    {
                        if (string.IsNullOrEmpty(error))
                            error = "loaded Unity watched method body differs for " +
                                typeName + " " + key;
                        return false;
                    }
                }

                if (!SameRuntimeInterfaces(definition, runtimeType))
                {
                    error = "loaded Unity watched interface set differs for " + typeName;
                    return false;
                }
            }

            error = null;
            return true;
        }

        private static MethodMapping FindUniqueProjectedMethodMapping(
            MethodMapping[] mappings, MethodDefinition definition)
        {
            if (mappings == null || definition == null) return null;
            int token = definition.MetadataToken.ToInt32();
            string key = MethodKey(definition);
            MethodMapping found = null;
            for (int index = 0; index < mappings.Length; index++)
            {
                MethodMapping candidate = mappings[index];
                if (candidate.ProjectedToken != token ||
                    !string.Equals(candidate.Key, key, StringComparison.Ordinal))
                    continue;
                if (found != null) return null;
                found = candidate;
            }
            return found;
        }

        private static bool TryCompareRuntimeMethodBody(MethodDefinition projected,
            MethodBase runtimeMethod, byte[] projectedImage, out string error)
        {
            error = "loaded Unity role body differs from its serialized projection";
            if (projected == null || !projected.HasBody || runtimeMethod == null ||
                projectedImage == null) return false;
            ReflectionMethodBody runtimeBody;
            byte[] runtimeIl;
            try
            {
                runtimeBody = runtimeMethod.GetMethodBody();
                runtimeIl = runtimeBody?.GetILAsByteArray();
            }
            catch (Exception) { return false; }
            if (runtimeBody == null || runtimeIl == null ||
                !TryExtractProjectedMethodIl(projectedImage, projected.RVA,
                    out byte[] projectedIl) ||
                !BytesEqual(runtimeIl, projectedIl) ||
                runtimeBody.MaxStackSize != projected.Body.MaxStackSize ||
                runtimeBody.InitLocals != projected.Body.InitLocals ||
                runtimeBody.LocalVariables.Count != projected.Body.Variables.Count ||
                runtimeBody.ExceptionHandlingClauses.Count !=
                    projected.Body.ExceptionHandlers.Count)
                return false;

            for (int index = 0; index < projected.Body.Variables.Count; index++)
                if (RuntimeTypeKey(runtimeBody.LocalVariables[index].LocalType) !=
                    TypeKey(projected.Body.Variables[index].VariableType)) return false;

            for (int index = 0; index < projected.Body.ExceptionHandlers.Count; index++)
            {
                ExceptionHandler handler = projected.Body.ExceptionHandlers[index];
                ExceptionHandlingClause clause =
                    runtimeBody.ExceptionHandlingClauses[index];
                string expectedKind = handler.HandlerType == ExceptionHandlerType.Catch
                    ? "Clause" : handler.HandlerType.ToString();
                int tryStart = BodyOffset(handler.TryStart, projectedIl.Length);
                int tryEnd = BodyOffset(handler.TryEnd, projectedIl.Length);
                int handlerStart = BodyOffset(handler.HandlerStart, projectedIl.Length);
                int handlerEnd = BodyOffset(handler.HandlerEnd, projectedIl.Length);
                int filterStart = BodyOffset(handler.FilterStart, projectedIl.Length);
                if (!string.Equals(clause.Flags.ToString(), expectedKind,
                        StringComparison.Ordinal) ||
                    clause.TryOffset != tryStart ||
                    clause.TryOffset + clause.TryLength != tryEnd ||
                    clause.HandlerOffset != handlerStart ||
                    clause.HandlerOffset + clause.HandlerLength != handlerEnd ||
                    (handler.HandlerType == ExceptionHandlerType.Filter &&
                        clause.FilterOffset != filterStart) ||
                    (handler.HandlerType == ExceptionHandlerType.Catch &&
                        RuntimeTypeKey(clause.CatchType) != TypeKey(handler.CatchType)))
                    return false;
            }
            error = null;
            return true;
        }

        private static int BodyOffset(Instruction instruction, int codeSize)
        {
            return instruction == null ? codeSize : instruction.Offset;
        }

        private static bool TryExtractProjectedMethodIl(byte[] image, int methodRva,
            out byte[] il)
        {
            il = null;
            if (image == null || methodRva <= 0 || image.Length < 64) return false;
            int peOffset = ReadInt32(image, 0x3C);
            if (!HasRange(image, peOffset, 24) || image[peOffset] != (byte)'P' ||
                image[peOffset + 1] != (byte)'E' || image[peOffset + 2] != 0 ||
                image[peOffset + 3] != 0) return false;
            int sectionCount = ReadUInt16(image, peOffset + 6);
            int optionalHeaderSize = ReadUInt16(image, peOffset + 20);
            int sectionsOffset = peOffset + 24 + optionalHeaderSize;
            if (sectionCount <= 0 || !HasRange(image, sectionsOffset,
                    checked(sectionCount * 40))) return false;

            int methodOffset = -1;
            for (int index = 0; index < sectionCount; index++)
            {
                int section = sectionsOffset + index * 40;
                int virtualAddress = ReadInt32(image, section + 12);
                int rawSize = ReadInt32(image, section + 16);
                int rawPointer = ReadInt32(image, section + 20);
                long relative = (long)methodRva - virtualAddress;
                if (relative < 0 || relative >= rawSize) continue;
                long candidate = (long)rawPointer + relative;
                if (candidate < 0 || candidate > int.MaxValue) return false;
                methodOffset = (int)candidate;
                break;
            }
            if (methodOffset < 0 || !HasRange(image, methodOffset, 1)) return false;

            int headerKind = image[methodOffset] & 0x3;
            int headerSize;
            int codeSize;
            if (headerKind == 0x2)
            {
                headerSize = 1;
                codeSize = image[methodOffset] >> 2;
            }
            else if (headerKind == 0x3)
            {
                if (!HasRange(image, methodOffset, 12)) return false;
                int flagsAndSize = ReadUInt16(image, methodOffset);
                headerSize = ((flagsAndSize >> 12) & 0xF) * 4;
                codeSize = ReadInt32(image, methodOffset + 4);
                if (headerSize < 12) return false;
            }
            else return false;

            if (codeSize < 0 || !HasRange(image, methodOffset + headerSize,
                    codeSize)) return false;
            il = new byte[codeSize];
            Buffer.BlockCopy(image, methodOffset + headerSize, il, 0, codeSize);
            return true;
        }

        private static bool HasRange(byte[] bytes, int offset, int count)
        {
            return bytes != null && offset >= 0 && count >= 0 &&
                offset <= bytes.Length - count;
        }

        private static int ReadUInt16(byte[] bytes, int offset)
        {
            return bytes[offset] | bytes[offset + 1] << 8;
        }

        private static int ReadInt32(byte[] bytes, int offset)
        {
            return bytes[offset] | bytes[offset + 1] << 8 |
                bytes[offset + 2] << 16 | bytes[offset + 3] << 24;
        }

        internal static bool MethodAttributesMatch(MethodDefinition definition,
            MethodBase runtime)
        {
            return MethodAttributesMatch(definition, runtime, null);
        }

        internal static bool MethodAttributesMatch(MethodDefinition definition,
            MethodBase runtime, MethodMapping mappedMethod)
        {
            if (definition == null || runtime == null) return false;
            if (runtime is MethodInfo info)
            {
                int runtimeReturnAttributes = (int)info.ReturnParameter.Attributes;
                if (runtimeReturnAttributes !=
                        (int)definition.MethodReturnType.Attributes &&
                    !CanNormalizeSyntheticRetval(definition, runtime, mappedMethod,
                        runtimeReturnAttributes) ||
                    RuntimeTypeKey(info.ReturnType) != TypeKey(definition.ReturnType))
                    return false;
            }
            else if (definition.Name != ".ctor" && definition.Name != ".cctor")
                return false;
            ParameterInfo[] parameters = runtime.GetParameters();
            if (parameters.Length != definition.Parameters.Count) return false;
            for (int index = 0; index < parameters.Length; index++)
                if ((int)parameters[index].Attributes !=
                    (int)definition.Parameters[index].Attributes ||
                    RuntimeTypeKey(parameters[index].ParameterType) !=
                    TypeKey(definition.Parameters[index].ParameterType))
                    return false;

            Type[] runtimeGenericParameters = runtime.IsGenericMethod
                ? runtime.GetGenericArguments() : Type.EmptyTypes;
            if (runtimeGenericParameters.Length != definition.GenericParameters.Count)
                return false;
            for (int index = 0; index < runtimeGenericParameters.Length; index++)
            {
                Type runtimeParameter = runtimeGenericParameters[index];
                GenericParameter definitionParameter = definition.GenericParameters[index];
                if (!runtimeParameter.IsGenericParameter ||
                    (int)runtimeParameter.GenericParameterAttributes !=
                        (int)definitionParameter.Attributes)
                    return false;
                Type[] runtimeConstraints = runtimeParameter.GetGenericParameterConstraints();
                if (runtimeConstraints.Length != definitionParameter.Constraints.Count)
                    return false;
                var expectedConstraints = new List<string>();
                var actualConstraints = new List<string>();
                for (int constraintIndex = 0;
                    constraintIndex < definitionParameter.Constraints.Count;
                    constraintIndex++)
                    expectedConstraints.Add(TypeKey(
                        definitionParameter.Constraints[constraintIndex]));
                for (int constraintIndex = 0; constraintIndex < runtimeConstraints.Length;
                    constraintIndex++)
                    actualConstraints.Add(RuntimeTypeKey(runtimeConstraints[constraintIndex]));
                expectedConstraints.Sort(StringComparer.Ordinal);
                actualConstraints.Sort(StringComparer.Ordinal);
                for (int constraintIndex = 0; constraintIndex < expectedConstraints.Count;
                    constraintIndex++)
                    if (!string.Equals(expectedConstraints[constraintIndex],
                            actualConstraints[constraintIndex], StringComparison.Ordinal))
                        return false;
            }
            return true;
        }

        internal static bool CanNormalizeSyntheticRetval(
            MethodDefinition definition, MethodBase runtime,
            MethodMapping mappedMethod, int runtimeReturnAttributes)
        {
            if (definition == null || runtime == null || mappedMethod == null ||
                !(runtime is MethodInfo) ||
                runtimeReturnAttributes !=
                    (int)System.Reflection.ParameterAttributes.Retval ||
                (int)definition.MethodReturnType.Attributes !=
                    (int)Mono.Cecil.ParameterAttributes.None ||
                mappedMethod.ReturnAttributes !=
                    (int)Mono.Cecil.ParameterAttributes.None ||
                mappedMethod.HasCustomModifiers ||
                !string.Equals(mappedMethod.Key, MethodKey(definition),
                    StringComparison.Ordinal)) return false;
            try
            {
                int token = definition.MetadataToken.ToInt32();
                Module runtimeModule = runtime.Module;
                return (mappedMethod.RawToken & unchecked((int)0xff000000)) ==
                        0x06000000 &&
                    mappedMethod.ProjectedToken == token &&
                    runtime.MetadataToken == token &&
                    runtimeModule != null &&
                    runtimeModule.ModuleVersionId == definition.Module.Mvid &&
                    string.Equals(runtimeModule.ScopeName, definition.Module.Name,
                        StringComparison.Ordinal) &&
                    string.Equals(runtimeModule.Assembly.GetName().Name,
                        definition.Module.Assembly.Name.Name, StringComparison.Ordinal);
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool SameInterfaces(TypeDefinition definition, TypeDefinition other)
        {
            if (definition.Interfaces.Count != other.Interfaces.Count) return false;
            var left = new List<string>();
            var right = new List<string>();
            for (int index = 0; index < definition.Interfaces.Count; index++)
                left.Add(TypeKey(definition.Interfaces[index].InterfaceType));
            for (int index = 0; index < other.Interfaces.Count; index++)
                right.Add(TypeKey(other.Interfaces[index].InterfaceType));
            left.Sort(StringComparer.Ordinal);
            right.Sort(StringComparer.Ordinal);
            for (int index = 0; index < left.Count; index++)
                if (left[index] != right[index]) return false;
            return true;
        }

        private static bool SameRuntimeInterfaces(TypeDefinition definition,
            Type runtimeType)
        {
            Type[] runtime = runtimeType.GetInterfaces();
            var expected = new List<string>();
            for (int index = 0; index < definition.Interfaces.Count; index++)
                expected.Add(TypeKey(definition.Interfaces[index].InterfaceType));
            expected.Sort(StringComparer.Ordinal);
            var actual = new List<string>();
            for (int index = 0; index < runtime.Length; index++)
                actual.Add(RuntimeTypeKey(runtime[index]));
            actual.Sort(StringComparer.Ordinal);
            if (actual.Count != expected.Count) return false;
            for (int index = 0; index < actual.Count; index++)
                if (actual[index] != expected[index]) return false;
            return true;
        }

        internal static MethodBase[] GetDeclaredMethods(Type type)
        {
            var members = new List<MethodBase>();
            const BindingFlags declared = BindingFlags.Public | BindingFlags.NonPublic |
                BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
            members.AddRange(type.GetMethods(declared));
            const BindingFlags instanceConstructors = BindingFlags.Public |
                BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly;
            members.AddRange(type.GetConstructors(instanceConstructors));
            ConstructorInfo cctor = type.TypeInitializer;
            if (cctor != null) members.Add(cctor);
            return members.ToArray();
        }

        private static bool TryFindMethod(TypeDefinition type, string name,
            string returnType, string[] parameterTypes, bool isStatic,
            out MethodDefinition method)
        {
            method = null;
            if (type == null) return false;
            int matches = 0;
            for (int index = 0; index < type.Methods.Count; index++)
            {
                MethodDefinition candidate = type.Methods[index];
                if (candidate.Name != name || candidate.ReturnType.FullName != returnType ||
                    candidate.IsStatic != isStatic ||
                    candidate.Parameters.Count != parameterTypes.Length) continue;
                bool same = true;
                for (int parameterIndex = 0; parameterIndex < parameterTypes.Length;
                    parameterIndex++)
                    if (candidate.Parameters[parameterIndex].ParameterType.FullName !=
                        parameterTypes[parameterIndex]) same = false;
                if (!same) continue;
                method = candidate;
                matches++;
            }
            return matches == 1 && method != null;
        }

        private static TypeDefinition FindType(ModuleDefinition module, string name)
        {
            TypeDefinition found = null;
            for (int index = 0; index < module.Types.Count; index++)
            {
                TypeDefinition candidate = FindType(module.Types[index], name);
                if (candidate == null) continue;
                if (found != null) return null;
                found = candidate;
            }
            return found;
        }

        private static TypeDefinition FindType(TypeDefinition type, string name)
        {
            if (string.Equals(type.FullName.Replace('/', '+'), name,
                    StringComparison.Ordinal)) return type;
            for (int index = 0; index < type.NestedTypes.Count; index++)
            {
                TypeDefinition found = FindType(type.NestedTypes[index], name);
                if (found != null) return found;
            }
            return null;
        }

        private static MethodDefinition FindMethod(ModuleDefinition module, int token)
        {
            for (int index = 0; index < module.Types.Count; index++)
            {
                MethodDefinition found = FindMethod(module.Types[index], token);
                if (found != null) return found;
            }
            return null;
        }

        private static MethodDefinition FindMethod(TypeDefinition type, int token)
        {
            for (int index = 0; index < type.Methods.Count; index++)
                if (type.Methods[index].MetadataToken.ToInt32() == token)
                    return type.Methods[index];
            for (int index = 0; index < type.NestedTypes.Count; index++)
            {
                MethodDefinition found = FindMethod(type.NestedTypes[index], token);
                if (found != null) return found;
            }
            return null;
        }

        private static MethodDefinition FindMethodByToken(ModuleDefinition module,
            int token) => FindMethod(module, token);

        internal static string MethodKey(MethodDefinition method)
        {
            return method.DeclaringType.FullName.Replace('/', '+') + "::" + method.Name +
                "|" + TypeKey(method.ReturnType) + "|" +
                string.Join(",", GetParameterKeys(method.Parameters)) + "|" +
                (method.IsStatic ? "static" : "instance") + "|" +
                method.GenericParameters.Count.ToString(CultureInfo.InvariantCulture);
        }

        internal static string MethodKey(MethodBase method)
        {
            string returnType = method is MethodInfo info ? RuntimeTypeKey(info.ReturnType) :
                "System.Void";
            return method.DeclaringType.FullName.Replace('/', '+') + "::" + method.Name +
                "|" + returnType + "|" + string.Join(",", GetParameterKeys(
                    method.GetParameters())) + "|" + (method.IsStatic ? "static" : "instance") +
                "|" + (method.IsGenericMethod ? method.GetGenericArguments().Length : 0)
                    .ToString(CultureInfo.InvariantCulture);
        }

        private static string MethodReferenceKey(MethodReference method)
        {
            return method.DeclaringType.FullName.Replace('/', '+') + "::" + method.Name +
                "|" + TypeKey(method.ReturnType) + "|" +
                string.Join(",", GetParameterKeys(method.Parameters)) + "|" +
                (method.HasThis ? "instance" : "static") + "|" +
                method.GenericParameters.Count.ToString(CultureInfo.InvariantCulture);
        }

        private static string MethodReferenceIdentityKey(MethodReference method)
        {
            return TypeIdentityKey(method.DeclaringType) + "::" + method.Name + "|" +
                TypeIdentityKey(method.ReturnType) + "|" +
                string.Join(",", GetParameterIdentityKeys(method.Parameters)) + "|" +
                (method.HasThis ? "instance" : "static") + "|" +
                method.GenericParameters.Count.ToString(CultureInfo.InvariantCulture);
        }

        private static string TypeIdentityKey(TypeReference type)
        {
            if (type == null) return "-";
            if (type is GenericParameter genericParameter)
                return (genericParameter.Type == GenericParameterType.Method ? "!!" : "!") +
                    genericParameter.Position.ToString(CultureInfo.InvariantCulture);
            if (type is RequiredModifierType required)
                return "modreq(" + TypeIdentityKey(required.ModifierType) + ")" +
                    TypeIdentityKey(required.ElementType);
            if (type is OptionalModifierType optional)
                return "modopt(" + TypeIdentityKey(optional.ModifierType) + ")" +
                    TypeIdentityKey(optional.ElementType);
            if (type is GenericInstanceType generic)
            {
                var arguments = new string[generic.GenericArguments.Count];
                for (int index = 0; index < arguments.Length; index++)
                    arguments[index] = TypeIdentityKey(generic.GenericArguments[index]);
                return TypeIdentityKey(generic.ElementType) + "<" +
                    string.Join(",", arguments) + ">";
            }
            if (type is TypeSpecification specification)
                return TypeIdentityKey(specification.ElementType) +
                    (type is ByReferenceType ? "&" :
                     type is PointerType ? "*" :
                     type is ArrayType array ? "[" + array.Rank.ToString(
                        CultureInfo.InvariantCulture) + "]" : string.Empty);
            string scope;
            if (type.Scope is AssemblyNameReference assembly)
                scope = assembly.FullName;
            else if (type.Scope is ModuleDefinition module)
                scope = module.Assembly?.Name?.FullName ?? module.Name;
            else if (type.Scope is ModuleReference moduleReference)
                scope = moduleReference.Name;
            else
                scope = type.Scope?.Name ?? string.Empty;
            return type.FullName.Replace('/', '+') + "@" + scope;
        }

        private static string[] GetParameterIdentityKeys(
            IList<ParameterDefinition> parameters)
        {
            var keys = new string[parameters.Count];
            for (int index = 0; index < parameters.Count; index++)
                keys[index] = TypeIdentityKey(parameters[index].ParameterType);
            return keys;
        }

        internal static string FieldKey(FieldReference field)
        {
            return field.DeclaringType.FullName.Replace('/', '+') + "::" +
                field.Name + "|" + TypeKey(field.FieldType);
        }

        internal static string FieldKey(FieldInfo field)
        {
            return field.DeclaringType.FullName.Replace('/', '+') + "::" +
                field.Name + "|" + RuntimeFieldTypeKey(field);
        }

        internal static bool RuntimeWatchedFieldTypeMatches(FieldInfo runtimeField,
            TypeReference projectedFieldType)
        {
            if (runtimeField == null || projectedFieldType == null) return false;
            try
            {
                Type[] requiredModifiers = runtimeField.GetRequiredCustomModifiers();
                Type[] optionalModifiers = runtimeField.GetOptionalCustomModifiers();
                TypeReference elementType = projectedFieldType;
                if (projectedFieldType is RequiredModifierType requiredModifier)
                {
                    if (requiredModifiers.Length != 1 || optionalModifiers.Length != 0 ||
                        HasCustomModifiers(requiredModifier.ElementType) ||
                        !IsSupportedVolatileModifier(requiredModifier.ModifierType,
                            requiredModifiers[0]))
                        return false;
                    elementType = requiredModifier.ElementType;
                }
                else if (requiredModifiers.Length != 0 || optionalModifiers.Length != 0 ||
                    HasCustomModifiers(projectedFieldType))
                {
                    return false;
                }
                return RuntimeTypeKey(runtimeField.FieldType) == TypeKey(elementType);
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool IsSupportedVolatileModifier(TypeReference projectedModifier,
            Type runtimeModifier)
        {
            const string volatileModifierName =
                "System.Runtime.CompilerServices.IsVolatile";
            if (projectedModifier == null || runtimeModifier == null ||
                projectedModifier.FullName != volatileModifierName ||
                runtimeModifier.FullName != volatileModifierName ||
                !(projectedModifier.Scope is AssemblyNameReference expectedAssembly) ||
                runtimeModifier.Assembly == null ||
                !IsCanonicalRuntimeVolatileModifier(runtimeModifier))
                return false;
            Assembly runtimeAssembly = runtimeModifier.Assembly;
            if (expectedAssembly.FullName == runtimeAssembly.GetName().FullName)
                return true;
            // The pinned Unity image uses a reviewed legacy mscorlib facade.
            return NativeBootstrapNativeConstructionMetadataPreflight
                    .TryMapCoreReference(expectedAssembly,
                        AppDomain.CurrentDomain.GetAssemblies(),
                        out Assembly mappedCore) &&
                ReferenceEquals(mappedCore, runtimeAssembly);
        }

        private static bool IsCanonicalRuntimeVolatileModifier(Type modifier)
        {
            if (modifier == null || modifier.FullName !=
                "System.Runtime.CompilerServices.IsVolatile") return false;
            Type canonical = typeof(object).Assembly.GetType(
                "System.Runtime.CompilerServices.IsVolatile", false, false);
            return canonical != null && modifier == canonical;
        }

        private static string RuntimeFieldTypeKey(FieldInfo field)
        {
            Type[] requiredModifiers = field.GetRequiredCustomModifiers();
            Type[] optionalModifiers = field.GetOptionalCustomModifiers();
            string typeKey = RuntimeTypeKey(field.FieldType);
            if (requiredModifiers.Length == 0 && optionalModifiers.Length == 0)
                return typeKey;
            if (requiredModifiers.Length == 1 && optionalModifiers.Length == 0 &&
                IsCanonicalRuntimeVolatileModifier(requiredModifiers[0]))
                return "modreq(System.Runtime.CompilerServices.IsVolatile)" + typeKey;
            return "unsupported-runtime-custom-modifiers|" + typeKey;
        }

        internal static string TypeKey(TypeReference type)
        {
            if (type == null) return "-";
            if (type is GenericParameter genericParameter)
                return (genericParameter.Type == GenericParameterType.Method ? "!!" : "!") +
                    genericParameter.Position.ToString(CultureInfo.InvariantCulture);
            if (type is RequiredModifierType required)
                return "modreq(" + TypeKey(required.ModifierType) + ")" +
                    TypeKey(required.ElementType);
            if (type is OptionalModifierType optional)
                return "modopt(" + TypeKey(optional.ModifierType) + ")" +
                    TypeKey(optional.ElementType);
            if (type is GenericInstanceType generic)
                return TypeKey(generic.ElementType) + "<" + string.Join(",",
                    GetTypeKeys(generic.GenericArguments)) + ">";
            if (type is ArrayType array)
                return TypeKey(array.ElementType) + "[" + array.Rank.ToString(
                    CultureInfo.InvariantCulture) + "]";
            if (type is ByReferenceType byReference)
                return TypeKey(byReference.ElementType) + "&";
            if (type is PointerType pointer)
                return TypeKey(pointer.ElementType) + "*";
            return type.FullName.Replace('/', '+');
        }

        internal static string RuntimeTypeKey(Type type)
        {
            if (type == null) return "-";
            if (type.IsGenericParameter)
                return (type.DeclaringMethod != null ? "!!" : "!") +
                    type.GenericParameterPosition.ToString(CultureInfo.InvariantCulture);
            if (type.IsByRef) return RuntimeTypeKey(type.GetElementType()) + "&";
            if (type.IsPointer) return RuntimeTypeKey(type.GetElementType()) + "*";
            if (type.IsArray) return RuntimeTypeKey(type.GetElementType()) + "[" +
                type.GetArrayRank().ToString(CultureInfo.InvariantCulture) + "]";
            if (type.IsGenericType)
            {
                Type definition = type.GetGenericTypeDefinition();
                Type[] arguments = type.GetGenericArguments();
                var keys = new string[arguments.Length];
                for (int index = 0; index < arguments.Length; index++)
                    keys[index] = RuntimeTypeKey(arguments[index]);
                return definition.FullName.Replace('/', '+') + "<" +
                    string.Join(",", keys) + ">";
            }
            return type.FullName.Replace('/', '+');
        }

        private static string[] GetTypeKeys(IList<TypeReference> types)
        {
            var keys = new string[types.Count];
            for (int index = 0; index < types.Count; index++)
                keys[index] = TypeKey(types[index]);
            return keys;
        }

        private static string[] GetParameterKeys(IList<ParameterDefinition> parameters)
        {
            var keys = new string[parameters.Count];
            for (int index = 0; index < parameters.Count; index++)
                keys[index] = TypeKey(parameters[index].ParameterType);
            return keys;
        }

        private static string[] GetParameterKeys(ParameterInfo[] parameters)
        {
            var keys = new string[parameters.Length];
            for (int index = 0; index < parameters.Length; index++)
                keys[index] = RuntimeTypeKey(parameters[index].ParameterType);
            return keys;
        }

        internal static bool MatchesMethodKey(string key, string declaringType,
            string methodName, string returnType, string[] parameterTypes,
            bool isStatic)
        {
            return key == declaringType + "::" + methodName + "|" + returnType + "|" +
                string.Join(",", parameterTypes ?? Array.Empty<string>()) + "|" +
                (isStatic ? "static" : "instance") + "|0";
        }

        private static bool IsReviewedFallbackMember(string key)
        {
            return IsReviewedRoleKey(key);
        }

        private static bool HasCustomModifiers(TypeReference type)
        {
            if (type == null) return true;
            if (type is RequiredModifierType || type is OptionalModifierType) return true;
            if (type is TypeSpecification specification)
                return HasCustomModifiers(specification.ElementType);
            if (type is GenericInstanceType generic)
            {
                for (int index = 0; index < generic.GenericArguments.Count; index++)
                    if (HasCustomModifiers(generic.GenericArguments[index])) return true;
            }
            return false;
        }

        private static bool HasCustomModifiers(IList<ParameterDefinition> parameters)
        {
            for (int index = 0; index < parameters.Count; index++)
                if (HasCustomModifiers(parameters[index].ParameterType)) return true;
            return false;
        }

        internal static string ToHex(byte[] bytes)
        {
            if (bytes == null) return string.Empty;
            var result = new StringBuilder(bytes.Length * 2);
            for (int index = 0; index < bytes.Length; index++)
                result.Append(bytes[index].ToString("X2", CultureInfo.InvariantCulture));
            return result.ToString();
        }

        internal static bool BytesEqual(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != right.Length) return false;
            for (int index = 0; index < left.Length; index++)
                if (left[index] != right[index]) return false;
            return true;
        }

        private static bool TryFindMethod(TypeDefinition type, string name,
            string returnType, string[] parameterTypes, bool isStatic,
            out MethodDefinition method, out int matches)
        {
            method = null;
            matches = 0;
            if (type == null) return false;
            for (int index = 0; index < type.Methods.Count; index++)
            {
                MethodDefinition candidate = type.Methods[index];
                if (candidate.Name != name || candidate.ReturnType.FullName != returnType ||
                    candidate.IsStatic != isStatic || candidate.Parameters.Count !=
                        parameterTypes.Length) continue;
                bool matched = true;
                for (int parameterIndex = 0; parameterIndex < parameterTypes.Length;
                    parameterIndex++)
                    if (candidate.Parameters[parameterIndex].ParameterType.FullName !=
                        parameterTypes[parameterIndex]) matched = false;
                if (!matched) continue;
                method = candidate;
                matches++;
            }
            return matches == 1;
        }

        private sealed class NoResolveAssemblyResolver : IAssemblyResolver
        {
            public AssemblyDefinition Resolve(AssemblyNameReference name) =>
                throw new InvalidOperationException("Cecil dependency resolution is forbidden");
            public AssemblyDefinition Resolve(AssemblyNameReference name,
                ReaderParameters parameters) =>
                throw new InvalidOperationException("Cecil dependency resolution is forbidden");
            public void Dispose() { }
        }

        internal sealed class LocalModuleMetadataResolver : IMetadataResolver
        {
            private ModuleDefinition module;
            private string assemblyIdentity;
            private readonly TypeDefinition methodImplOptions;
            private readonly AssemblyNameReference coreReference;
            private int externalScopeRequests;
            private int unsupportedTypeSpecRequests;

            internal int ExternalScopeRequests => externalScopeRequests;
            internal int UnsupportedTypeSpecRequests => unsupportedTypeSpecRequests;

            internal LocalModuleMetadataResolver() { }

            internal LocalModuleMetadataResolver(TypeDefinition admittedMethodImplOptions,
                AssemblyNameReference admittedCoreReference)
            {
                if (!HasExactMethodImplOptionsSchema(admittedMethodImplOptions,
                        typeof(System.Runtime.CompilerServices.MethodImplOptions)) ||
                    admittedCoreReference == null ||
                    admittedCoreReference.Name != "mscorlib")
                    throw new ArgumentException(
                        "Only the exact admitted MethodImplOptions core typedef is supported.");
                methodImplOptions = admittedMethodImplOptions;
                coreReference = admittedCoreReference;
            }

            internal void Attach(ModuleDefinition module)
            {
                if (this.module != null)
                    throw new InvalidOperationException(
                        "local metadata resolver is already attached");
                this.module = module;
                assemblyIdentity = module.Assembly?.Name?.FullName ?? string.Empty;
            }

            public TypeDefinition Resolve(TypeReference type)
            {
                if (type == null) return null;
                if (type is TypeSpecification)
                {
                    unsupportedTypeSpecRequests++;
                    return null;
                }
                if (IsAdmittedMethodImplOptionsReference(type))
                    return methodImplOptions;
                if (!HasLocalScope(type.Scope))
                {
                    externalScopeRequests++;
                    return null;
                }
                return FindType(module, type.FullName.Replace('/', '+'));
            }

            public FieldDefinition Resolve(FieldReference field)
            {
                if (field == null) return null;
                if (IsAdmittedMethodImplOptionsReference(field.DeclaringType))
                {
                    externalScopeRequests++;
                    return null;
                }
                TypeDefinition type = Resolve(field.DeclaringType);
                if (type == null) return null;
                FieldDefinition found = null;
                string key = FieldKey(field);
                for (int index = 0; index < type.Fields.Count; index++)
                {
                    FieldDefinition candidate = type.Fields[index];
                    if (FieldKey(candidate) != key) continue;
                    if (found != null) return null;
                    found = candidate;
                }
                return found;
            }

            public MethodDefinition Resolve(MethodReference method)
            {
                if (method == null) return null;
                if (IsAdmittedMethodImplOptionsReference(method.DeclaringType))
                {
                    externalScopeRequests++;
                    return null;
                }
                TypeDefinition type = Resolve(method.DeclaringType);
                if (type == null) return null;
                MethodDefinition found = null;
                string key = MethodReferenceIdentityKey(method);
                for (int index = 0; index < type.Methods.Count; index++)
                {
                    MethodDefinition candidate = type.Methods[index];
                    if (!string.Equals(MethodReferenceIdentityKey(candidate), key,
                            StringComparison.Ordinal)) continue;
                    if (found != null) return null;
                    found = candidate;
                }
                return found;
            }

            private bool HasLocalScope(IMetadataScope scope)
            {
                if (module == null) return false;
                if (ReferenceEquals(scope, module)) return true;
                if (scope is AssemblyNameReference assembly)
                    return string.Equals(assembly.FullName, assemblyIdentity,
                        StringComparison.Ordinal);
                return false;
            }

            private bool IsAdmittedMethodImplOptionsReference(TypeReference type)
            {
                return type != null && methodImplOptions != null &&
                    string.Equals(type.FullName,
                        "System.Runtime.CompilerServices.MethodImplOptions",
                        StringComparison.Ordinal) &&
                    type.Scope is AssemblyNameReference reference &&
                    NativeBootstrapNativeConstructionMetadataPreflight.SameIdentity(
                        reference, coreReference);
            }
        }
    }

    /// <summary>
    /// Currentness receipt for the finite trusted-loader projection. File
    /// digests stay raw custody facts; projected member mappings are separate
    /// metadata authority and only cover the reviewed Unity surface.
    /// </summary>
    internal sealed class NativeBootstrapUnityLoaderProjectionReceipt : IDisposable
    {
        internal sealed class LoaderCustody : IDisposable
        {
            internal readonly Assembly Assembly;
            internal readonly Module Module;
            internal readonly string FullPath;
            internal readonly string Identity;
            internal readonly Guid Mvid;
            internal readonly long Length;
            internal readonly DateTime LastWriteUtc;
            internal readonly byte[] Hash;
            internal readonly NativeBootstrapBackingContentSnapshot BackingContent;
            internal readonly string SimpleName;
            internal readonly Version Version;

            private LoaderCustody(Assembly assembly, string path, long length,
                DateTime lastWriteUtc, byte[] hash,
                NativeBootstrapBackingContentSnapshot backingContent, Guid mvid)
            {
                Assembly = assembly;
                Module = assembly.ManifestModule;
                FullPath = path;
                Identity = assembly.GetName().FullName;
                Mvid = mvid;
                Length = length;
                LastWriteUtc = lastWriteUtc;
                Hash = (byte[])hash.Clone();
                BackingContent = backingContent;
                SimpleName = assembly.GetName().Name;
                Version = assembly.GetName().Version;
            }

            internal static bool TryCapture(Assembly[] loadedAssemblies,
                string path, string simpleName, string fileName, Version version,
                Guid expectedMvid, string expectedHash, out LoaderCustody custody,
                out byte[] bytes, out string error)
            {
                custody = null;
                bytes = null;
                error = "pinned loader runtime identity or backing image is unavailable";
                Assembly exact = null;
                int matches = 0;
                Assembly[] loaded = loadedAssemblies ??
                    AppDomain.CurrentDomain.GetAssemblies();
                for (int index = 0; index < loaded.Length; index++)
                {
                    Assembly candidate = loaded[index];
                    if (candidate == null || candidate.IsDynamic) continue;
                    AssemblyName name;
                    try { name = candidate.GetName(); }
                    catch (Exception) { continue; }
                    if (string.Equals(name.Name, simpleName, StringComparison.Ordinal))
                    {
                        exact = candidate;
                        matches++;
                    }
                }
                if (matches != 1 || exact == null ||
                    !string.Equals(exact.GetName().Name, simpleName,
                        StringComparison.Ordinal) || exact.GetName().Version != version ||
                    exact.ReflectionOnly)
                {
                    error = "pinned loader runtime identity is missing, duplicate, or has a different version";
                    return false;
                }
                try
                {
                    path = System.IO.Path.GetFullPath(path);
                    if (!string.Equals(System.IO.Path.GetFullPath(exact.Location), path,
                            StringComparison.Ordinal) ||
                        !string.Equals(System.IO.Path.GetFileName(exact.Location),
                            fileName, StringComparison.Ordinal) ||
                        !string.Equals(System.IO.Path.GetFullPath(
                            exact.ManifestModule.FullyQualifiedName), path,
                            StringComparison.Ordinal) ||
                        exact.ManifestModule.ModuleVersionId != expectedMvid)
                    {
                        error = "pinned loader module path or MVID does not match its admitted file";
                        return false;
                    }
                    if (!NativeBootstrapUnityLoaderProjectionSnapshot.TryReadPinnedFile(
                            path, expectedHash, out bytes, out byte[] hash,
                            out long length, out DateTime lastWriteUtc, out error))
                        return false;
                    NativeBootstrapBackingContentSnapshot backingContent =
                        NativeBootstrapBackingContentSnapshot.TryCreate(bytes,
                            hash, length);
                    custody = new LoaderCustody(exact, path, length, lastWriteUtc,
                        hash, backingContent, expectedMvid);
                    if (!custody.IsCurrent(out error))
                    {
                        custody.Dispose();
                        custody = null;
                        return false;
                    }
                    error = null;
                    return true;
                }
                catch (Exception exception)
                {
                    error = "pinned loader identity could not be inspected: " +
                        exception.GetType().FullName;
                    return false;
                }
            }

            internal bool IsCurrent(out string error)
            {
                if (!IsIdentityCurrent(out error)) return false;
                error = "pinned loader backing bytes changed after projection admission";
                if (!NativeBootstrapUnityLoaderProjectionSnapshot.IsCapturedFileCurrent(
                        FullPath, Length, LastWriteUtc, Hash, BackingContent))
                    return false;
                error = null;
                return true;
            }

            internal bool IsBackingContentCurrent(out string error)
            {
                return IsCurrent(out error);
            }

            internal bool IsIdentityCurrent(out string error)
            {
                error = "pinned loader custody changed after projection admission";
                try
                {
                    Assembly[] loaded = AppDomain.CurrentDomain.GetAssemblies();
                    int matches = 0;
                    Assembly exact = null;
                    for (int index = 0; index < loaded.Length; index++)
                    {
                        Assembly candidate = loaded[index];
                        if (candidate != null && !candidate.IsDynamic &&
                            string.Equals(LoadedAssemblyNames.SimpleName(candidate), SimpleName,
                                StringComparison.Ordinal))
                        {
                            matches++;
                            exact = candidate;
                        }
                    }
                    if (matches != 1 || !ReferenceEquals(exact, Assembly) ||
                        !ReferenceEquals(exact.ManifestModule, Module) ||
                        exact.GetName().Version != Version ||
                        !string.Equals(exact.GetName().FullName, Identity,
                            StringComparison.Ordinal) ||
                        !string.Equals(System.IO.Path.GetFullPath(exact.Location),
                            FullPath, StringComparison.Ordinal) ||
                        !string.Equals(System.IO.Path.GetFullPath(
                            exact.ManifestModule.FullyQualifiedName), FullPath,
                            StringComparison.Ordinal) ||
                        exact.ManifestModule.ModuleVersionId != Mvid)
                        return false;
                }
                catch (Exception) { return false; }
                error = null;
                return true;
            }

            public void Dispose() { }
        }

        internal Assembly UnityAssembly { get; }
        internal Module UnityModule { get; }
        internal string UnityPath { get; }
        internal Guid UnityMvid { get; }
        internal long UnityLength { get; }
        internal DateTime UnityLastWriteUtc { get; }
        internal byte[] UnityHash { get; }
        internal NativeBootstrapBackingContentSnapshot BackingContent { get; }
        internal LoaderCustody Preloader { get; }
        internal LoaderCustody BepInEx { get; }
        internal MethodBase GetLogEvents { get; }
        internal MethodBase Initialize { get; }
        internal MethodBase Start { get; }
        private readonly int initializerMaxStackSize;
        private readonly byte[] initializerIl;
        private readonly NativeBootstrapUnityLoaderProjectionSnapshot.MethodMapping[]
            mappings;
        private readonly NativeBootstrapUnityLoaderProjectionSnapshot.FieldMapping[]
            fieldMappings;
        private readonly string unityIdentity;

        internal NativeBootstrapUnityLoaderProjectionReceipt(Assembly unityAssembly,
            Module unityModule, string unityPath, long unityLength,
            DateTime unityLastWriteUtc, byte[] unityHash,
            NativeBootstrapBackingContentSnapshot backingContent,
            LoaderCustody preloader, LoaderCustody bepinex,
            MethodDefinition getLogEvents, MethodDefinition initialize,
            MethodDefinition start, int expectedInitializerMaxStackSize,
            byte[] expectedInitializerIl,
            NativeBootstrapUnityLoaderProjectionSnapshot.MethodMapping[] mappings,
            NativeBootstrapUnityLoaderProjectionSnapshot.FieldMapping[] fields)
        {
            UnityAssembly = unityAssembly;
            UnityModule = unityModule;
            UnityPath = unityPath;
            UnityMvid = unityModule.ModuleVersionId;
            unityIdentity = unityAssembly.GetName().FullName;
            UnityLength = unityLength;
            UnityLastWriteUtc = unityLastWriteUtc;
            UnityHash = (byte[])unityHash.Clone();
            BackingContent = backingContent;
            Preloader = preloader;
            BepInEx = bepinex;
            GetLogEvents = ResolveLoaderMethod(preloader.Assembly, getLogEvents);
            Initialize = ResolveLoaderMethod(bepinex.Assembly, initialize);
            Start = ResolveLoaderMethod(bepinex.Assembly, start);
            initializerMaxStackSize = expectedInitializerMaxStackSize;
            initializerIl = expectedInitializerIl == null
                ? Array.Empty<byte>() : (byte[])expectedInitializerIl.Clone();
            this.mappings = (NativeBootstrapUnityLoaderProjectionSnapshot.MethodMapping[])
                mappings.Clone();
            fieldMappings =
                (NativeBootstrapUnityLoaderProjectionSnapshot.FieldMapping[])fields.Clone();
        }

        internal bool TryGetMappedRuntimeMethod(int rawToken, string declaringType,
            string methodName, string returnType, string[] parameterTypes,
            bool isStatic, out MethodBase runtimeMethod, out int projectedToken,
            out string error)
        {
            runtimeMethod = null;
            projectedToken = 0;
            error = "raw Unity MethodDef has no exact reviewed projection mapping";
            NativeBootstrapUnityLoaderProjectionSnapshot.MethodMapping found = null;
            for (int index = 0; index < mappings.Length; index++)
            {
                var candidate = mappings[index];
                if (candidate.RawToken != rawToken ||
                    !NativeBootstrapUnityLoaderProjectionSnapshot.MatchesMethodKey(candidate.Key,
                        declaringType, methodName, returnType, parameterTypes,
                        isStatic)) continue;
                if (found != null) return false;
                found = candidate;
            }
            if (found == null) return false;
            Type type = UnityAssembly.GetType(declaringType, false, false);
            if (type == null || !ReferenceEquals(type.Assembly, UnityAssembly) ||
                !ReferenceEquals(type.Module, UnityModule)) return false;
            MethodBase[] methods =
                NativeBootstrapUnityLoaderProjectionSnapshot.GetDeclaredMethods(type);
            for (int index = 0; index < methods.Length; index++)
            {
                MethodBase candidate = methods[index];
                if (candidate.MetadataToken != found.ProjectedToken ||
                    !string.Equals(
                        NativeBootstrapUnityLoaderProjectionSnapshot.MethodKey(candidate), found.Key,
                        StringComparison.Ordinal)) continue;
                if (runtimeMethod != null) return false;
                runtimeMethod = candidate;
            }
            if (runtimeMethod == null || !ReferenceEquals(runtimeMethod.Module,
                    UnityModule))
            {
                error = "runtime Unity member does not match the reparsed projected token";
                return false;
            }
            projectedToken = found.ProjectedToken;
            error = null;
            return true;
        }

        internal bool TryGetFallbackMetadata(MethodBase runtimeMethod,
            out int returnAttributes, out bool hasCustomModifiers,
            out string error)
        {
            returnAttributes = 0;
            hasCustomModifiers = true;
            error = "runtime Unity method is not a reviewed mapped member";
            if (runtimeMethod == null || !ReferenceEquals(runtimeMethod.Module,
                    UnityModule)) return false;
            string key;
            try { key =
                NativeBootstrapUnityLoaderProjectionSnapshot.MethodKey(runtimeMethod); }
            catch (Exception) { return false; }
            NativeBootstrapUnityLoaderProjectionSnapshot.MethodMapping found = null;
            for (int index = 0; index < mappings.Length; index++)
            {
                var candidate = mappings[index];
                if (!candidate.FallbackReviewed || candidate.Key != key ||
                    candidate.ProjectedToken != runtimeMethod.MetadataToken) continue;
                if (found != null) return false;
                found = candidate;
            }
            if (found == null) return false;
            if (!IsIdentityCurrent(out error)) return false;
            if (found.HasCustomModifiers)
            {
                error = "reviewed Unity MethodDef contains a custom modifier";
                return false;
            }
            returnAttributes = found.ReturnAttributes;
            hasCustomModifiers = found.HasCustomModifiers;
            error = null;
            return true;
        }

        internal bool TryGetFallbackMetadata(FieldInfo runtimeField,
            int projectedToken, out string error)
        {
            error = "runtime Unity field is not a reviewed mapped operand";
            if (runtimeField == null || !ReferenceEquals(runtimeField.Module, UnityModule) ||
                runtimeField.MetadataToken != projectedToken) return false;
            string key;
            try
            {
                key = NativeBootstrapUnityLoaderProjectionSnapshot.FieldKey(runtimeField);
            }
            catch (Exception) { return false; }
            NativeBootstrapUnityLoaderProjectionSnapshot.FieldMapping found = null;
            for (int index = 0; index < fieldMappings.Length; index++)
            {
                var candidate = fieldMappings[index];
                if (!candidate.FallbackReviewed || candidate.Key != key ||
                    candidate.ProjectedToken != projectedToken) continue;
                if (found != null) return false;
                found = candidate;
            }
            if (found == null ||
                !IsIdentityCurrent(out error)) return false;
            error = found.HasCustomModifiers
                ? "reviewed Unity FieldDef contains a custom modifier"
                : null;
            return !found.HasCustomModifiers;
        }

        internal bool IsCurrent(out string error)
        {
            if (!IsIdentityCurrent(out error)) return false;
            if (!FileCustodyIsCurrent(UnityPath, UnityLength,
                    UnityLastWriteUtc, UnityHash, BackingContent) ||
                !IsLoaderBackingContentCurrent(out _))
            {
                error = "trusted loader or raw Unity backing bytes changed after admission";
                return false;
            }
            error = null;
            return true;
        }

        internal bool IsLoaderBackingContentCurrent(out string error)
        {
            if (!IsIdentityCurrent(out error)) return false;
            if (!Preloader.IsBackingContentCurrent(out _) ||
                !BepInEx.IsBackingContentCurrent(out _))
            {
                error = "trusted loader backing bytes changed after admission";
                return false;
            }
            error = null;
            return true;
        }

        internal bool IsIdentityCurrent(out string error)
        {
            error = "trusted Unity projection custody changed after admission";
            try
            {
                if (!IsUniqueLoaded(UnityAssembly, "UnityEngine.CoreModule") ||
                    !ReferenceEquals(UnityAssembly.ManifestModule, UnityModule) ||
                    UnityModule.ModuleVersionId != UnityMvid ||
                    !string.Equals(UnityModule.ScopeName,
                        "UnityEngine.CoreModule.dll", StringComparison.Ordinal) ||
                    !string.Equals(UnityAssembly.GetName().FullName, unityIdentity,
                        StringComparison.Ordinal) ||
                    !string.Equals(System.IO.Path.GetFullPath(UnityAssembly.Location),
                        UnityPath, StringComparison.Ordinal) ||
                    !Preloader.IsIdentityCurrent(out _) ||
                    !BepInEx.IsIdentityCurrent(out _) ||
                    !ValidateRuntimeInitializer()) return false;
            }
            catch (Exception) { return false; }
            error = null;
            return true;
        }

        internal string BindingFingerprint =>
            unityIdentity + "\n" + UnityPath + "\n" +
            NativeBootstrapUnityLoaderProjectionSnapshot.ToHex(UnityHash) + "\n" +
            Preloader.Identity + "\n" + Preloader.FullPath + "\n" +
            NativeBootstrapUnityLoaderProjectionSnapshot.ToHex(Preloader.Hash) + "\n" +
            BepInEx.Identity + "\n" + BepInEx.FullPath + "\n" +
            NativeBootstrapUnityLoaderProjectionSnapshot.ToHex(BepInEx.Hash) + "\n" +
            initializerMaxStackSize.ToString(CultureInfo.InvariantCulture) + "\n" +
            NativeBootstrapUnityLoaderProjectionSnapshot.ToHex(initializerIl);

        private bool ValidateRuntimeInitializer()
        {
            Type app = UnityAssembly.GetType("UnityEngine.Application", false, false);
            ConstructorInfo cctor = app?.TypeInitializer;
            if (cctor == null || !ReferenceEquals(cctor.Module, UnityModule) ||
                cctor.Attributes != (ReflectionMethodAttributes.Private |
                    ReflectionMethodAttributes.Static |
                    ReflectionMethodAttributes.HideBySig |
                    ReflectionMethodAttributes.SpecialName |
                    ReflectionMethodAttributes.RTSpecialName))
                return false;
            ReflectionMethodBody body;
            try { body = cctor.GetMethodBody(); }
            catch (Exception) { return false; }
            byte[] il = body?.GetILAsByteArray();
            if (body == null || il == null || il.Length != 18 ||
                body.MaxStackSize != initializerMaxStackSize || body.InitLocals ||
                body.LocalVariables.Count != 0 ||
                body.ExceptionHandlingClauses.Count != 0 ||
                !NativeBootstrapUnityLoaderProjectionSnapshot.BytesEqual(
                    il, initializerIl) ||
                il[0] != 0x14 || il[1] != 0x16 || il[2] != 0x28 ||
                il[7] != 0x28 || il[12] != 0x28 || il[17] != 0x2A)
                return false;
            try
            {
                MethodBase logEvents = UnityModule.ResolveMethod(BitConverter.ToInt32(il, 3));
                MethodBase initialize = UnityModule.ResolveMethod(BitConverter.ToInt32(il, 8));
                MethodBase start = UnityModule.ResolveMethod(BitConverter.ToInt32(il, 13));
                return SameMethod(logEvents, GetLogEvents) &&
                    SameMethod(initialize, Initialize) && SameMethod(start, Start);
            }
            catch (Exception) { return false; }
        }

        private static bool SameMethod(MethodBase left, MethodBase right)
        {
            return left != null && right != null && left.Module == right.Module &&
                left.MetadataToken == right.MetadataToken &&
                left.DeclaringType == right.DeclaringType && left.Name == right.Name;
        }

        private static bool IsUniqueLoaded(Assembly expected, string simpleName)
        {
            Assembly[] loaded = AppDomain.CurrentDomain.GetAssemblies();
            int count = 0;
            Assembly match = null;
            for (int index = 0; index < loaded.Length; index++)
            {
                Assembly candidate = loaded[index];
                if (candidate == null || candidate.IsDynamic) continue;
                if (string.Equals(LoadedAssemblyNames.SimpleName(candidate), simpleName,
                        StringComparison.Ordinal))
                {
                    count++;
                    match = candidate;
                }
            }
            return count == 1 && ReferenceEquals(match, expected);
        }

        private static bool FileCustodyIsCurrent(string path, long length,
            DateTime writeUtc, byte[] hash,
            NativeBootstrapBackingContentSnapshot backingContent)
        {
            return NativeBootstrapUnityLoaderProjectionSnapshot.IsCapturedFileCurrent(
                path, length, writeUtc, hash, backingContent);
        }

        internal static MethodBase ResolveLoaderMethod(Assembly assembly,
            MethodDefinition expected)
        {
            if (assembly == null || expected == null) return null;
            Type type = assembly.GetType(expected.DeclaringType.FullName,
                false, false);
            if (type == null || !ReferenceEquals(type.Assembly, assembly) ||
                !ReferenceEquals(type.Module, assembly.ManifestModule)) return null;
            MethodBase[] methods =
                NativeBootstrapUnityLoaderProjectionSnapshot.GetDeclaredMethods(type);
            string key = NativeBootstrapUnityLoaderProjectionSnapshot.MethodKey(expected);
            MethodBase found = null;
            for (int index = 0; index < methods.Length; index++)
            {
                MethodBase candidate = methods[index];
                if (!string.Equals(
                        NativeBootstrapUnityLoaderProjectionSnapshot.MethodKey(candidate), key,
                        StringComparison.Ordinal))
                    continue;
                if (found != null) return null;
                found = candidate;
            }
            return found;
        }

        public void Dispose()
        {
            Preloader.Dispose();
            BepInEx.Dispose();
        }
    }
}
