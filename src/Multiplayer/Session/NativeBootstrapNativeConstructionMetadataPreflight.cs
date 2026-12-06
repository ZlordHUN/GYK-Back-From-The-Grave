using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using RuntimeHelpers = System.Runtime.CompilerServices.RuntimeHelpers;
using System.Security.Cryptography;
using System.Text;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace GraveyardKeeperCoop.Multiplayer
{
    internal enum NativeBootstrapInstalledImageProfileKind : byte
    {
        None = 0,
        HistoricalX64 = 1,
        CurrentX86 = 2,
    }

    /// <summary>
    /// Exact game-image identities admitted by the reviewed native H1 path.
    /// Each MVID selects a hash/length pin; H1 serializer closure additionally
    /// requires Unity CoreModule and firstpass to come from the same profile.
    /// These profiles describe backing files and do not attest loaded bytes
    /// beyond the existing trusted-loader and watched-surface checks.
    /// </summary>
    internal static class NativeBootstrapInstalledImageProfiles
    {
        internal const string NativeAssemblyCSharpSha256 =
            "E72E4270E4B88DD0A87CA23C9CF1750AEC4C4A0FEDB40B6D2DAE7902FC9C7FD8";
        private const string UnityCoreSha256X64 =
            "F9E9D9D92998AA326C9469EBDF66CC77A415BBB09F2C7A4C3622991A2EA5F308";
        private static readonly Guid UnityCoreMvidX64 = new Guid(
            "CD921286-721B-4B2B-848C-201E3629379F");
        private const string FirstPassSha256X64 =
            "9DC6DEF3B7715DD27EEB168DDC0AF47E31C6F38D3FBEE24BF592899392026498";
        private const long FirstPassLengthX64 = 2314752L;
        private static readonly Guid FirstPassMvidX64 = new Guid(
            "7B81560F-FEE5-4BDD-AC8C-058E486C8A3F");

        private const string UnityCoreSha256X86 =
            "9C6BF05FFBA201F33FF1196EB015794B69825BC4CD74C55B6191016A5CC69882";
        private static readonly Guid UnityCoreMvidX86 = new Guid(
            "D35049B8-7566-4388-84B7-889FF5854C29");
        private const string FirstPassSha256X86 =
            "C3F69FCEBD4187059D43A4E824EED4909D3D90E32570E8943AAE92F50A157A1E";
        private const long FirstPassLengthX86 = 2314240L;
        private static readonly Guid FirstPassMvidX86 = new Guid(
            "8109471B-1FE3-40EF-9451-EEB5C9BEE350");

        internal static bool TryGetUnityCorePin(Guid mvid, out string sha256,
            out NativeBootstrapInstalledImageProfileKind profile)
        {
            if (mvid == UnityCoreMvidX64)
            {
                sha256 = UnityCoreSha256X64;
                profile = NativeBootstrapInstalledImageProfileKind.HistoricalX64;
                return true;
            }
            if (mvid == UnityCoreMvidX86)
            {
                sha256 = UnityCoreSha256X86;
                profile = NativeBootstrapInstalledImageProfileKind.CurrentX86;
                return true;
            }
            sha256 = null;
            profile = NativeBootstrapInstalledImageProfileKind.None;
            return false;
        }

        internal static bool TryGetFirstPassPin(Guid mvid, out string sha256,
            out long length, out NativeBootstrapInstalledImageProfileKind profile)
        {
            if (mvid == FirstPassMvidX64)
            {
                sha256 = FirstPassSha256X64;
                length = FirstPassLengthX64;
                profile = NativeBootstrapInstalledImageProfileKind.HistoricalX64;
                return true;
            }
            if (mvid == FirstPassMvidX86)
            {
                sha256 = FirstPassSha256X86;
                length = FirstPassLengthX86;
                profile = NativeBootstrapInstalledImageProfileKind.CurrentX86;
                return true;
            }
            sha256 = null;
            length = 0;
            profile = NativeBootstrapInstalledImageProfileKind.None;
            return false;
        }

        internal static bool TryGetH1Pair(Guid unityMvid, Guid firstPassMvid,
            out string unitySha256, out string firstPassSha256,
            out long firstPassLength)
        {
            unitySha256 = null;
            firstPassSha256 = null;
            firstPassLength = 0;
            if (!TryGetUnityCorePin(unityMvid, out string unityPin,
                    out NativeBootstrapInstalledImageProfileKind unityProfile) ||
                !TryGetFirstPassPin(firstPassMvid, out string firstPassPin,
                    out long firstPassBytes,
                    out NativeBootstrapInstalledImageProfileKind firstPassProfile) ||
                unityProfile != firstPassProfile)
                return false;
            unitySha256 = unityPin;
            firstPassSha256 = firstPassPin;
            firstPassLength = firstPassBytes;
            return true;
        }

        internal static bool MatchesUnityCoreImage(
            NativeBootstrapNativeConstructionMetadataSnapshot snapshot,
            Assembly unityAssembly)
        {
            try
            {
                return snapshot != null && unityAssembly != null &&
                    TryGetUnityCorePin(unityAssembly.ManifestModule.ModuleVersionId,
                        out string expectedHash, out _) &&
                    snapshot.MatchesImageSha256(unityAssembly, expectedHash);
            }
            catch (Exception) { return false; }
        }
    }

    /// <summary>
    /// Immutable exact bytes retained for small admitted backing files. The
    /// private clone is never exposed; every currentness check still streams
    /// and compares the complete file contents.
    /// </summary>
    internal sealed class NativeBootstrapBackingContentSnapshot
    {
        internal const int MaximumRetainedBytes = 4 * 1024 * 1024;
        private const int CompareChunkBytes = 64 * 1024;
        private readonly byte[] capturedBytes;
        private readonly byte[] acceptedHash;

        private NativeBootstrapBackingContentSnapshot(byte[] bytes, byte[] hash)
        {
            capturedBytes = bytes;
            acceptedHash = hash;
        }

        internal static NativeBootstrapBackingContentSnapshot TryCreate(
            byte[] sourceBytes, byte[] acceptedHash, long expectedLength)
        {
            if (sourceBytes == null || acceptedHash == null ||
                expectedLength <= 0 || expectedLength > MaximumRetainedBytes ||
                sourceBytes.LongLength != expectedLength || acceptedHash.Length != 32)
                return null;

            try
            {
                byte[] capturedBytes = (byte[])sourceBytes.Clone();
                byte[] acceptedHashCopy = (byte[])acceptedHash.Clone();
                byte[] actualHash;
                using (SHA256 sha = SHA256.Create())
                    actualHash = sha.ComputeHash(capturedBytes);
                if (!BytesEqual(actualHash, acceptedHashCopy)) return null;
                return new NativeBootstrapBackingContentSnapshot(capturedBytes,
                    acceptedHashCopy);
            }
            catch (Exception) { return null; }
        }

        internal bool MatchesStream(Stream stream)
        {
            if (stream == null || !stream.CanRead || !stream.CanSeek) return false;
            try
            {
                long expectedLength = capturedBytes.LongLength;
                if (stream.Length != expectedLength) return false;
                byte[] buffer = new byte[CompareChunkBytes];
                long offset = 0;
                while (offset < expectedLength)
                {
                    int requested = (int)Math.Min(buffer.Length,
                        expectedLength - offset);
                    int read = stream.Read(buffer, 0, requested);
                    if (read <= 0 || read > requested) return false;
                    for (int index = 0; index < read; index++)
                        if (buffer[index] != capturedBytes[(int)offset + index])
                            return false;
                    offset += read;
                }

                return stream.Length == expectedLength &&
                    stream.ReadByte() == -1 && stream.Length == expectedLength;
            }
            catch (Exception) { return false; }
        }

        internal bool IsFileCurrent(string path, long expectedLength,
            DateTime expectedLastWriteUtc, byte[] expectedHash)
        {
            if (string.IsNullOrEmpty(path) || expectedLength != capturedBytes.LongLength ||
                !BytesEqual(acceptedHash, expectedHash))
                return false;
            try
            {
                var before = new FileInfo(path);
                before.Refresh();
                if (!before.Exists || before.Length != expectedLength ||
                    before.LastWriteTimeUtc != expectedLastWriteUtc) return false;

                using (var stream = new FileStream(path, FileMode.Open,
                           FileAccess.Read, FileShare.Read))
                    if (!MatchesStream(stream)) return false;

                var after = new FileInfo(path);
                after.Refresh();
                return after.Exists && after.Length == expectedLength &&
                    after.LastWriteTimeUtc == expectedLastWriteUtc;
            }
            catch (Exception) { return false; }
        }

        private static bool BytesEqual(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != right.Length)
                return false;
            for (int index = 0; index < left.Length; index++)
                if (left[index] != right[index]) return false;
            return true;
        }
    }

    /// <summary>
    /// A metadata-only, bounded preflight for the exact native construction
    /// methods. It never resolves a Cecil reference or asks the runtime to
    /// bind an unapproved scope. The retained source image and hash remain
    /// available until the caller finishes its reflection/profile checks.
    /// This compatibility helper assumes trusted unchanged file-backed loading:
    /// path, identity, and MVID checks do not prove that loaded image bytes equal
    /// the backing bytes. A reused-MVID backing-file substitution before
    /// validation is outside this helper's guarantee.
    /// </summary>
    internal sealed class NativeBootstrapNativeConstructionMetadataSnapshot : IDisposable
    {
        private readonly List<NativeBootstrapNativeConstructionMetadataPreflight.Image> images;
        private readonly NativeBootstrapNativeConstructionMetadataPreflight.Image nativeImage;
        private readonly NativeBootstrapNativeConstructionMetadataPreflight.Image unityImage;
        private readonly Assembly nativeAssembly;

        internal Assembly UnityAssembly => unityImage.RuntimeAssembly;
        internal ModuleDefinition NativeModule => nativeImage.Definition.MainModule;

        internal NativeBootstrapNativeConstructionImageAdmissionReceipt
            CreateAdmissionReceipt()
        {
            return new NativeBootstrapNativeConstructionImageAdmissionReceipt(images);
        }

        internal NativeBootstrapNativeConstructionMetadataSnapshot(Assembly native,
            NativeBootstrapNativeConstructionMetadataPreflight.Image nativeFile,
            NativeBootstrapNativeConstructionMetadataPreflight.Image unityFile,
            List<NativeBootstrapNativeConstructionMetadataPreflight.Image> openedImages)
        {
            nativeAssembly = native;
            nativeImage = nativeFile;
            unityImage = unityFile;
            images = openedImages;
        }

        internal bool IsStable(out string error)
        {
            for (int index = 0; index < images.Count; index++)
            {
                if (!images[index].IsStable())
                {
                    error = "a backing metadata image changed during validation";
                    return false;
                }
            }

            try
            {
                if (!string.Equals(Path.GetFullPath(nativeAssembly.Location),
                        nativeImage.Path, StringComparison.Ordinal) ||
                    nativeAssembly.ManifestModule.ModuleVersionId !=
                        nativeImage.Definition.MainModule.Mvid)
                {
                    error = "loaded native module identity changed during validation";
                    return false;
                }
            }
            catch (Exception)
            {
                error = "loaded native module identity became unavailable";
                return false;
            }

            error = null;
            return true;
        }

        /// <summary>
        /// Matches an installed-image allowlist against the exact bytes already
        /// retained in this passive snapshot. This binds fresh-producer
        /// semantic evidence to the same native/Unity images whose metadata
        /// tokens and bodies were inspected, instead of reopening a path and
        /// comparing an unrelated dynamically computed digest.
        /// </summary>
        internal bool MatchesImageSha256(Assembly assembly, string expectedHex)
        {
            if (assembly == null || string.IsNullOrEmpty(expectedHex) ||
                expectedHex.Length != 64) return false;
            try
            {
                for (int index = 0; index < images.Count; index++)
                {
                    NativeBootstrapNativeConstructionMetadataPreflight.Image candidate =
                        images[index];
                    if (!ReferenceEquals(candidate.RuntimeAssembly, assembly)) continue;
                    if (!string.Equals(Path.GetFileName(candidate.Path),
                            ReferenceEquals(assembly,
                                nativeAssembly) ? "Assembly-CSharp.dll" :
                                "UnityEngine.CoreModule.dll", StringComparison.Ordinal))
                        return false;
                    for (int byteIndex = 0; byteIndex < candidate.Hash.Length; byteIndex++)
                    {
                        string pair = candidate.Hash[byteIndex].ToString("X2",
                            CultureInfo.InvariantCulture);
                        if (expectedHex[byteIndex * 2] != pair[0] ||
                            expectedHex[byteIndex * 2 + 1] != pair[1]) return false;
                    }
                    return true;
                }
            }
            catch (Exception) { return false; }
            return false;
        }

        /// <summary>
        /// Proves that the exact loaded runtime metadata member has no custom
        /// modifiers by its MethodDef/FieldDef token in this still-open,
        /// file-backed snapshot. This is used only when the runtime cannot
        /// expose a signature blob for a valid loaded metadata token; it is
        /// not a token-only or assembly-name fallback.
        /// </summary>
        internal bool TryProveNoCustomModifiers(MemberInfo member, out string error)
        {
            error = "loaded member is not bound to an admitted metadata definition";
            if (member == null) return false;
            try
            {
                if (member is MethodBase method)
                    return TryGetMethodReturnAttributes(method, out _, out error);

                if (member is FieldInfo)
                {
                    if (!TryFindAdmittedImage(member, out var admittedImage,
                            out int token, out error))
                        return false;
                    if (admittedImage.UnityProjection != null)
                        return admittedImage.UnityProjection.Receipt
                            .TryGetFallbackMetadata((FieldInfo)member, token, out error);
                    FieldDefinition definition = FindFieldDefinition(
                        admittedImage.Definition.MainModule, token);
                    if (definition == null || HasCustomModifier(definition.FieldType, 0))
                    {
                        error = "FieldDef metadata is absent or contains a custom modifier";
                        return false;
                    }
                    error = null;
                    return true;
                }
                return false;
            }
            catch (Exception exception)
            {
                error = "admitted metadata token could not be checked safely: " +
                    exception.GetType().FullName;
                return false;
            }
        }

        /// <summary>
        /// Returns return-parameter flags from the exact admitted MethodDef,
        /// while also proving that its full return/parameter type signature
        /// contains no required or optional custom modifiers.
        /// </summary>
        internal bool TryGetMethodReturnAttributes(MethodBase method,
            out int returnAttributes, out string error)
        {
            returnAttributes = 0;
            error = "loaded method is not bound to an admitted MethodDef";
            if (method == null || !TryFindAdmittedImage(method, out var admittedImage,
                    out int token, out error))
                return false;
            try
            {
                if (admittedImage.UnityProjection != null)
                    return admittedImage.UnityProjection.Receipt
                        .TryGetFallbackMetadata(method, out returnAttributes, out _,
                            out error);
                MethodDefinition definition = FindMethodDefinition(
                    admittedImage.Definition.MainModule, token);
                if (definition == null ||
                    HasCustomModifier(definition.MethodReturnType.ReturnType, 0))
                {
                    error = "MethodDef return metadata is absent or contains a custom modifier";
                    return false;
                }
                for (int index = 0; index < definition.Parameters.Count; index++)
                {
                    if (HasCustomModifier(definition.Parameters[index].ParameterType, 0))
                    {
                        error = "MethodDef parameter metadata contains a custom modifier";
                        return false;
                    }
                }
                returnAttributes = (int)definition.MethodReturnType.Attributes;
                error = null;
                return true;
            }
            catch (Exception exception)
            {
                error = "admitted MethodDef token could not be checked safely: " +
                    exception.GetType().FullName;
                return false;
            }
        }

        private bool TryFindAdmittedImage(MemberInfo member,
            out NativeBootstrapNativeConstructionMetadataPreflight.Image admittedImage,
            out int metadataToken, out string error)
        {
            admittedImage = null;
            metadataToken = 0;
            error = "loaded member is not bound to an admitted metadata definition";
            if (member == null) return false;
            try
            {
                Module runtimeModule = member.Module;
                if (runtimeModule == null) return false;
                Assembly runtimeAssembly = runtimeModule.Assembly;
                if (runtimeAssembly == null ||
                    !ReferenceEquals(runtimeModule, runtimeAssembly.ManifestModule))
                    return false;
                Guid runtimeMvid = runtimeModule.ModuleVersionId;
                for (int index = 0; index < images.Count; index++)
                {
                    NativeBootstrapNativeConstructionMetadataPreflight.Image candidate =
                        images[index];
                    if (!ReferenceEquals(candidate.RuntimeAssembly, runtimeAssembly) ||
                        candidate.Definition.MainModule.Mvid != runtimeMvid)
                        continue;
                    if (admittedImage != null)
                    {
                        admittedImage = null;
                        return false;
                    }
                    admittedImage = candidate;
                }
                if (admittedImage == null) return false;
                metadataToken = member.MetadataToken;
                error = null;
                return true;
            }
            catch (Exception exception)
            {
                admittedImage = null;
                metadataToken = 0;
                error = "loaded module/token identity could not be checked safely: " +
                    exception.GetType().FullName;
                return false;
            }
        }

        private static MethodDefinition FindMethodDefinition(ModuleDefinition module,
            int metadataToken)
        {
            for (int typeIndex = 0; typeIndex < module.Types.Count; typeIndex++)
            {
                MethodDefinition found = FindMethodDefinition(module.Types[typeIndex],
                    metadataToken);
                if (found != null) return found;
            }
            return null;
        }

        private static MethodDefinition FindMethodDefinition(TypeDefinition type,
            int metadataToken)
        {
            for (int index = 0; index < type.Methods.Count; index++)
                if (type.Methods[index].MetadataToken.ToInt32() == metadataToken)
                    return type.Methods[index];
            for (int index = 0; index < type.NestedTypes.Count; index++)
            {
                MethodDefinition found = FindMethodDefinition(type.NestedTypes[index],
                    metadataToken);
                if (found != null) return found;
            }
            return null;
        }

        private static FieldDefinition FindFieldDefinition(ModuleDefinition module,
            int metadataToken)
        {
            for (int typeIndex = 0; typeIndex < module.Types.Count; typeIndex++)
            {
                FieldDefinition found = FindFieldDefinition(module.Types[typeIndex],
                    metadataToken);
                if (found != null) return found;
            }
            return null;
        }

        private static FieldDefinition FindFieldDefinition(TypeDefinition type,
            int metadataToken)
        {
            for (int index = 0; index < type.Fields.Count; index++)
                if (type.Fields[index].MetadataToken.ToInt32() == metadataToken)
                    return type.Fields[index];
            for (int index = 0; index < type.NestedTypes.Count; index++)
            {
                FieldDefinition found = FindFieldDefinition(type.NestedTypes[index],
                    metadataToken);
                if (found != null) return found;
            }
            return null;
        }

        private static bool HasCustomModifier(TypeReference type, int depth)
        {
            if (type == null || depth > 32) return true;
            if (type is RequiredModifierType || type is OptionalModifierType)
                return true;
            if (type is GenericInstanceType generic)
            {
                if (HasCustomModifier(generic.ElementType, depth + 1)) return true;
                for (int index = 0; index < generic.GenericArguments.Count; index++)
                    if (HasCustomModifier(generic.GenericArguments[index], depth + 1))
                        return true;
                return false;
            }
            if (type is FunctionPointerType functionPointer)
            {
                if (HasCustomModifier(functionPointer.ReturnType, depth + 1)) return true;
                for (int index = 0; index < functionPointer.Parameters.Count; index++)
                    if (HasCustomModifier(functionPointer.Parameters[index].ParameterType,
                            depth + 1))
                        return true;
                return false;
            }
            if (type is TypeSpecification specification)
                return HasCustomModifier(specification.ElementType, depth + 1);
            return false;
        }

        public void Dispose()
        {
            for (int index = images.Count - 1; index >= 0; index--)
                images[index].Dispose();
        }
    }

    /// <summary>
    /// One observation of the loaded assembly set, shared by the nested reads
    /// of a single synchronous fence evaluation. The set is read once when the
    /// outermost scope on a thread is entered and discarded when that scope
    /// returns. It is never kept across evaluations, frames or threads. A
    /// read made outside every scope observes the loaded set directly.
    /// </summary>
    internal struct NativeFenceAssemblyObservationScope : IDisposable
    {
        [ThreadStatic] private static Assembly[] observed;
        [ThreadStatic] private static int nesting;
#if NATIVE_CONSTRUCTION_FIXTURE
        private static int directObservationsForTest;
        /// <summary>How often the loaded set was enumerated directly.</summary>
        internal static int DirectObservationsForTest =>
            System.Threading.Volatile.Read(ref directObservationsForTest);
        internal static void ResetDirectObservationsForTest() =>
            System.Threading.Interlocked.Exchange(ref directObservationsForTest, 0);
#endif

        private static Assembly[] Enumerate()
        {
#if NATIVE_CONSTRUCTION_FIXTURE
            System.Threading.Interlocked.Increment(ref directObservationsForTest);
#endif
            return AppDomain.CurrentDomain.GetAssemblies();
        }

        /// <summary>
        /// Opens the scope of one fence evaluation on the calling thread and
        /// takes the observation that every nested read of this evaluation
        /// reuses. Dispose it when the evaluation returns.
        /// </summary>
        internal static NativeFenceAssemblyObservationScope Enter()
        {
            if (nesting++ == 0)
            {
                try { observed = Enumerate(); }
                catch (Exception) { observed = null; }
            }
            return default(NativeFenceAssemblyObservationScope);
        }

        /// <summary>
        /// The loaded assembly set observed at the entry of the enclosing
        /// fence evaluation, or a direct observation when no scope is open.
        /// </summary>
        internal static Assembly[] Observe()
        {
            Assembly[] current = observed;
            return current != null ? current : Enumerate();
        }

        /// <summary>Discards the observation when the outermost scope returns.</summary>
        public void Dispose()
        {
            if (nesting > 0 && --nesting == 0) observed = null;
        }
    }

    /// <summary>
    /// Immutable evidence for the exact file-backed images whose complete
    /// contents were hashed during native construction admission. The parsed
    /// Cecil metadata can be disposed after admission; callers retain this
    /// receipt and cheaply recheck loaded assembly/module identities at each
    /// passive fence; active cache and owner fences also re-hash exact
    /// admitted content without repeating Cecil parsing. Hash reads are bounded
    /// to the admitted file length so concurrent growth cannot make a main-
    /// thread fence consume an unbounded stream.
    /// </summary>
    /// <summary>
    /// A loaded assembly's name never changes, but <see cref="Assembly.GetName()"/>
    /// builds a new AssemblyName on every call (tens of microseconds on Mono). The
    /// native fences compare every loaded assembly's name on every check, so they
    /// read it from here; a name that cannot be read still throws as before.
    /// </summary>
    internal static class LoadedAssemblyNames
    {
        private sealed class Names
        {
            internal string FullName;
            internal string SimpleName;
        }

        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Assembly, Names> Cache =
            new System.Runtime.CompilerServices.ConditionalWeakTable<Assembly, Names>();

        internal static string FullName(Assembly assembly) => Get(assembly).FullName;

        internal static string SimpleName(Assembly assembly) => Get(assembly).SimpleName;

        private static Names Get(Assembly assembly) =>
            Cache.GetValue(assembly, owner =>
            {
                AssemblyName name = owner.GetName();
                return new Names { FullName = name.FullName, SimpleName = name.Name };
            });
    }

    /// <summary>
    /// Inside one synchronous native bootstrap step (the initial map capture,
    /// the detached root-serializer probe), the same file-content and
    /// patch-graph proofs ran once per world object: about 22 ms each, over a
    /// minute per new world. Within an open scope a successful full
    /// verification may stand for <see cref="WindowSeconds"/>; every call still
    /// runs the cheap identity and file-metadata checks, and a failure is never
    /// reused. A patch-graph proof also records the exact patch objects it
    /// read (a shape) and stands only while every later call reads the same
    /// ones, so a patch added or removed since, even inside one check, is
    /// always proved again in full. Each step's own boundary checks
    /// (post-capture fences, publication, the probe's closing fence) run
    /// outside the scope or under <see cref="Suspend"/>, so they always
    /// perform the full verification. Main thread only: the state is
    /// thread-static.
    /// </summary>
    internal static class NativeBootstrapFenceMemo
    {
        internal const double WindowSeconds = 0.5;
        private static readonly long WindowTicks =
            (long)(System.Diagnostics.Stopwatch.Frequency * WindowSeconds);

        private sealed class Entry
        {
            internal long VerifiedAt;
            internal string Tag;
            internal object[] Shape;
        }

        private sealed class ReferenceKeyComparer : IEqualityComparer<object>
        {
            internal static readonly ReferenceKeyComparer Instance = new ReferenceKeyComparer();
            public new bool Equals(object x, object y) => ReferenceEquals(x, y);
            public int GetHashCode(object obj) => RuntimeHelpers.GetHashCode(obj);
        }

        [ThreadStatic] private static int depth;
        [ThreadStatic] private static int suspended;
        [ThreadStatic] private static Dictionary<object, Entry> verified;

        internal static bool IsActive => depth > 0 && suspended == 0;

        /// <summary>Opens a reuse scope for one synchronous step.</summary>
        internal static IDisposable Enter()
        {
            depth++;
            if (verified == null)
                verified = new Dictionary<object, Entry>(ReferenceKeyComparer.Instance);
            return new Scope(exitDepth: true);
        }

        /// <summary>Forces full verification for a boundary check inside a scope.</summary>
        internal static IDisposable Suspend()
        {
            suspended++;
            return new Scope(exitDepth: false);
        }

        internal static bool IsFresh(object key, string tag) =>
            IsFreshCore(key, tag, null, requireShape: false);

        /// <summary>
        /// A recent proof stands only when <paramref name="shape"/> holds the
        /// same objects, in the same order, as the shape recorded with it.
        /// A missing shape never stands.
        /// </summary>
        internal static bool IsFresh(object key, string tag, object[] shape) =>
            shape != null && IsFreshCore(key, tag, shape, requireShape: true);

        private static bool IsFreshCore(object key, string tag, object[] shape,
            bool requireShape)
        {
            if (!IsActive || key == null || verified == null ||
                !verified.TryGetValue(key, out Entry entry) ||
                !string.Equals(entry.Tag, tag, StringComparison.Ordinal))
                return false;
            if (requireShape && !HasSameShape(entry.Shape, shape))
                return false;
            return System.Diagnostics.Stopwatch.GetTimestamp() - entry.VerifiedAt <= WindowTicks;
        }

        private static bool HasSameShape(object[] recorded, object[] current)
        {
            if (recorded == null || current == null ||
                recorded.Length != current.Length)
                return false;
            for (int index = 0; index < recorded.Length; index++)
                if (!ReferenceEquals(recorded[index], current[index]))
                    return false;
            return true;
        }

        internal static void RecordVerified(object key, string tag) =>
            RecordVerifiedCore(key, tag, null);

        /// <summary>Records a full proof together with the shape it read.</summary>
        internal static void RecordVerified(object key, string tag, object[] shape)
        {
            if (shape == null) return;
            RecordVerifiedCore(key, tag, shape);
        }

        private static void RecordVerifiedCore(object key, string tag, object[] shape)
        {
            if (!IsActive || key == null || verified == null) return;
            verified[key] = new Entry
            {
                VerifiedAt = System.Diagnostics.Stopwatch.GetTimestamp(),
                Tag = tag,
                Shape = shape
            };
        }

        private sealed class Scope : IDisposable
        {
            private readonly bool exitDepth;
            private bool disposed;

            internal Scope(bool exitDepth) { this.exitDepth = exitDepth; }

            public void Dispose()
            {
                if (disposed) return;
                disposed = true;
                if (!exitDepth)
                {
                    if (suspended > 0) suspended--;
                    return;
                }
                if (depth > 0) depth--;
                if (depth == 0) verified?.Clear();
            }
        }
    }

    internal sealed class NativeBootstrapNativeConstructionImageAdmissionReceipt
    {
        internal enum UnityImageAdmissionMode
        {
            OrdinaryFileBacked,
            TrustedLoaderProjection,
        }

        private sealed class ImageEvidence
        {
            internal readonly Assembly Assembly;
            internal readonly string AssemblyIdentity;
            internal readonly string Path;
            internal readonly Guid ModuleVersionId;
            internal readonly long Length;
            internal readonly DateTime LastWriteUtc;
            internal readonly byte[] ContentHash;
            internal readonly NativeBootstrapBackingContentSnapshot BackingContent;
            internal readonly NativeBootstrapUnityLoaderProjectionReceipt
                UnityProjectionReceipt;
            internal readonly bool UsesUnityProjection;

            internal ImageEvidence(
                NativeBootstrapNativeConstructionMetadataPreflight.Image image)
            {
                Assembly = image.RuntimeAssembly;
                AssemblyIdentity = image.RuntimeAssembly.GetName().FullName;
                Path = image.Path;
                ModuleVersionId = image.Definition.MainModule.Mvid;
                Length = image.Length;
                LastWriteUtc = image.LastWriteUtc;
                ContentHash = (byte[])image.Hash.Clone();
                BackingContent = image.BackingContent;
                UnityProjectionReceipt = image.UnityProjection?.Receipt;
                UsesUnityProjection = image.UnityProjection != null;
            }
        }

        private readonly ImageEvidence[] images;

        internal string FullContentFingerprint { get; }

        internal bool ContainsAssembly(Assembly assembly)
        {
            if (assembly == null) return false;
            for (int index = 0; index < images.Length; index++)
                if (ReferenceEquals(images[index].Assembly, assembly)) return true;
            return false;
        }

        internal bool TryGetUnityImageAdmission(Assembly assembly,
            out UnityImageAdmissionMode mode,
            out NativeBootstrapUnityLoaderProjectionReceipt projection,
            out string error)
        {
            mode = default(UnityImageAdmissionMode);
            projection = null;
            error = "the exact Unity image admission mode is unavailable or ambiguous";
            if (assembly == null) return false;
            ImageEvidence found = null;
            for (int index = 0; index < images.Length; index++)
            {
                ImageEvidence image = images[index];
                if (!ReferenceEquals(image.Assembly, assembly)) continue;
                if (found != null) return false;
                found = image;
            }
            if (found == null ||
                !string.Equals(assembly.GetName().Name, "UnityEngine.CoreModule",
                    StringComparison.Ordinal) ||
                !string.Equals(System.IO.Path.GetFileName(found.Path),
                    "UnityEngine.CoreModule.dll", StringComparison.Ordinal))
                return false;

            if (found.UsesUnityProjection)
            {
                if (found.UnityProjectionReceipt == null ||
                    !ReferenceEquals(found.UnityProjectionReceipt.UnityAssembly,
                        assembly))
                {
                    error = "projected Unity evidence is incomplete or bound to another runtime assembly";
                    return false;
                }
                mode = UnityImageAdmissionMode.TrustedLoaderProjection;
                projection = found.UnityProjectionReceipt;
            }
            else
            {
                if (found.UnityProjectionReceipt != null)
                {
                    error = "ordinary Unity evidence unexpectedly carries projection metadata";
                    return false;
                }
                mode = UnityImageAdmissionMode.OrdinaryFileBacked;
            }

            error = null;
            return true;
        }

        internal NativeBootstrapNativeConstructionImageAdmissionReceipt(
            IList<NativeBootstrapNativeConstructionMetadataPreflight.Image> admittedImages)
        {
            if (admittedImages == null || admittedImages.Count == 0)
                throw new ArgumentException("At least one admitted image is required.",
                    nameof(admittedImages));

            images = new ImageEvidence[admittedImages.Count];
            var fingerprint = new StringBuilder();
            for (int index = 0; index < admittedImages.Count; index++)
            {
                ImageEvidence image = new ImageEvidence(admittedImages[index]);
                images[index] = image;
                fingerprint.Append(image.AssemblyIdentity).Append('\n')
                    .Append(image.Path).Append('\n')
                    .Append(image.ModuleVersionId.ToString("N")).Append('\n')
                    .Append(image.Length.ToString(CultureInfo.InvariantCulture)).Append('\n')
                    .Append(image.LastWriteUtc.Ticks.ToString(
                        CultureInfo.InvariantCulture)).Append('\n');
                for (int byteIndex = 0; byteIndex < image.ContentHash.Length; byteIndex++)
                    fingerprint.Append(image.ContentHash[byteIndex].ToString("X2",
                        CultureInfo.InvariantCulture));
                if (image.UnityProjectionReceipt != null)
                    fingerprint.Append('\n').Append(
                        image.UnityProjectionReceipt.BindingFingerprint);
                fingerprint.Append('\n');
            }
            using (SHA256 algorithm = SHA256.Create())
            {
                byte[] digest = algorithm.ComputeHash(Encoding.UTF8.GetBytes(
                    fingerprint.ToString()));
                var encoded = new StringBuilder(digest.Length * 2);
                for (int index = 0; index < digest.Length; index++)
                    encoded.Append(digest[index].ToString("X2",
                        CultureInfo.InvariantCulture));
                FullContentFingerprint = encoded.ToString();
            }
        }

        internal bool IsLoadedIdentitySetCurrent(out string error)
        {
            return IsLoadedIdentitySetCurrent(
                NativeFenceAssemblyObservationScope.Observe(), out error);
        }

        internal bool IsLoadedIdentitySetCurrent(Assembly[] loaded,
            out string error)
        {
            error = "a retained native construction dependency identity changed";
            try
            {
                if (loaded == null) return false;
                for (int index = 0; index < images.Length; index++)
                {
                    ImageEvidence admitted = images[index];
                    int matches = 0;
                    Assembly exact = null;
                    for (int loadedIndex = 0; loadedIndex < loaded.Length; loadedIndex++)
                    {
                        Assembly candidate = loaded[loadedIndex];
                        if (candidate == null || !string.Equals(
                                LoadedAssemblyNames.FullName(candidate), admitted.AssemblyIdentity,
                                StringComparison.Ordinal))
                            continue;
                        matches++;
                        exact = candidate;
                    }
                    if (matches != 1 || !ReferenceEquals(exact, admitted.Assembly) ||
                        !string.Equals(Path.GetFullPath(admitted.Assembly.Location),
                            admitted.Path, StringComparison.Ordinal) ||
                        admitted.Assembly.ManifestModule.ModuleVersionId !=
                            admitted.ModuleVersionId)
                        return false;

                    if (admitted.UnityProjectionReceipt != null &&
                        !admitted.UnityProjectionReceipt.IsIdentityCurrent(out _))
                        return false;

                    var file = new FileInfo(admitted.Path);
                    file.Refresh();
                    if (!file.Exists || file.Length != admitted.Length ||
                        file.LastWriteTimeUtc != admitted.LastWriteUtc)
                        return false;
                }
            }
            catch (Exception)
            {
                return false;
            }
            error = null;
            return true;
        }

        // Diagnostics only: how often the backing content was re-validated
        // and how long those validations took in total.
        internal static long BackingContentCurrentCalls;
        internal static long BackingContentCurrentElapsedTicks;

        internal bool IsBackingContentCurrent(out string error)
        {
            long startedTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
            try { return IsBackingContentCurrentCore(out error); }
            finally
            {
                System.Threading.Interlocked.Increment(
                    ref BackingContentCurrentCalls);
                System.Threading.Interlocked.Add(
                    ref BackingContentCurrentElapsedTicks,
                    System.Diagnostics.Stopwatch.GetTimestamp() - startedTimestamp);
            }
        }

        private bool IsBackingContentCurrentCore(out string error)
        {
            error = "a retained native construction backing image changed after admission";
            if (!IsLoadedIdentitySetCurrent(out _)) return false;
            // Inside one capture step a content proof that just passed stands for
            // a short window; the file metadata is still checked on every call.
            bool contentRecentlyVerified = NativeBootstrapFenceMemo.IsFresh(this, null);
            try
            {
                for (int index = 0; index < images.Length; index++)
                {
                    ImageEvidence admitted = images[index];
                    if (contentRecentlyVerified)
                    {
                        var current = new FileInfo(admitted.Path);
                        current.Refresh();
                        if (!current.Exists || current.Length != admitted.Length ||
                            current.LastWriteTimeUtc != admitted.LastWriteUtc)
                            return false;
                        continue;
                    }
                    if (admitted.BackingContent != null)
                    {
                        if (!admitted.BackingContent.IsFileCurrent(admitted.Path,
                                admitted.Length, admitted.LastWriteUtc,
                                admitted.ContentHash))
                            return false;
                    }
                    else
                    {
                        using (FileStream stream = new FileStream(admitted.Path,
                            FileMode.Open, FileAccess.Read, FileShare.Read))
                        {
                            if (stream.Length != admitted.Length ||
                                !TryComputeHashOfExactLength(stream, admitted.Length,
                                    out byte[] hash) ||
                                !BytesEqual(admitted.ContentHash, hash))
                                return false;
                        }
                        var file = new FileInfo(admitted.Path);
                        file.Refresh();
                        if (!file.Exists || file.Length != admitted.Length ||
                            file.LastWriteTimeUtc != admitted.LastWriteUtc)
                            return false;
                    }
                    if (admitted.UnityProjectionReceipt != null &&
                        !admitted.UnityProjectionReceipt
                            .IsLoaderBackingContentCurrent(out _))
                        return false;
                }
            }
            catch (Exception)
            {
                return false;
            }
            if (!contentRecentlyVerified) NativeBootstrapFenceMemo.RecordVerified(this, null);
            error = null;
            return true;
        }

        internal static bool TryComputeHashOfExactLength(Stream stream,
            long expectedLength, out byte[] hash)
        {
            hash = null;
            if (stream == null || !stream.CanRead || !stream.CanSeek ||
                expectedLength < 0)
                return false;

            try
            {
                if (stream.Length != expectedLength) return false;
                using (SHA256 algorithm = SHA256.Create())
                {
                    byte[] buffer = new byte[64 * 1024];
                    long remaining = expectedLength;
                    while (remaining > 0)
                    {
                        int requested = (int)Math.Min(buffer.Length, remaining);
                        int read = stream.Read(buffer, 0, requested);
                        if (read <= 0) return false;
                        algorithm.TransformBlock(buffer, 0, read, buffer, 0);
                        remaining -= read;
                    }

                    // Detect growth without reading beyond one byte. FileShare.Read
                    // prevents writers on Windows; the explicit check keeps the
                    // read bounded on platforms where sharing flags are advisory.
                    if (stream.Length != expectedLength || stream.ReadByte() != -1)
                        return false;
                    algorithm.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                    hash = algorithm.Hash;
                    return hash != null;
                }
            }
            catch (Exception)
            {
                hash = null;
                return false;
            }
        }

        private static bool BytesEqual(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != right.Length)
                return false;
            for (int index = 0; index < left.Length; index++)
                if (left[index] != right[index]) return false;
            return true;
        }
    }

    internal static class NativeBootstrapNativeConstructionMetadataPreflight
    {
        private const int MaximumImageBytes = 268435456;
        private const int MaximumAncestryDepth = 32;
        private const int MaximumAncestryNodes = 256;
        private const uint ForwarderFlag = 0x00200000;

        private static readonly string[] NativeTypeNames =
        {
            "Item", "SmartExpression", "GameRes", "QuestSystem",
            "AchievementsSystem", "SerializableGameMap", "CraftsInventory",
            "SavedDungeonsList", "SavedWorkersList", "PlayersTavernEngine",
            "DLCRefugees.RefugeeCampData", "DLCRefugees.RefugeeInfo",
            "GameLogics", "KnownNPCList", "ItemDefinition", "QuestState",
            "QuestDefinition", "SerializableWGO", "MobSpawner", "BalanceBaseObject",
            "SerializedTechPointDrop", "ObjectCraftDefinition", "CraftDefinition",
            "DungeonGenerator.SavedDungeon", "Worker", "WorldGameObject", "LogicData",
            "KnownNPC", "CustomNetworkBehaviour", "WorldSimpleObject",
            "LazyConsts", "MobSpawner+SerializableSpawner",
            "PlayersTavernEngine+GDPointLock",
        };

        private static readonly string[] UnityStructuralTypeNames =
        {
            "UnityEngine.ISerializationCallbackReceiver",
            "UnityEngine.MonoBehaviour",
            "UnityEngine.Behaviour",
            "UnityEngine.Component",
            "UnityEngine.Object",
            "UnityEngine.Vector2",
            "UnityEngine.Mathf",
        };

        private static readonly string[] ProjectedUnityStructuralTypeNames =
        {
            "UnityEngine.ISerializationCallbackReceiver",
            "UnityEngine.MonoBehaviour",
            "UnityEngine.Behaviour",
            "UnityEngine.Component",
            "UnityEngine.Object",
            "UnityEngine.Vector2",
            "UnityEngine.Vector3",
            "UnityEngine.Quaternion",
            "UnityEngine.Mathf",
        };

        private static readonly string[] CoreTypeNames =
        {
            "System.Void", "System.Boolean", "System.Int32", "System.Int64",
            "System.Single", "System.String", "System.Object", "System.ValueType",
            "System.Enum", "System.IEquatable`1", "System.IFormattable",
            "System.Collections.Generic.List`1",
            "System.Collections.Generic.Dictionary`2",
        };

        private sealed class Role
        {
            internal readonly string TypeName;
            internal readonly string MethodName;
            internal readonly string[] Parameters;

            internal Role(string typeName, string methodName, params string[] parameters)
            {
                TypeName = typeName;
                MethodName = methodName;
                Parameters = parameters;
            }
        }

        private readonly struct AncestryKey : IEquatable<AncestryKey>
        {
            private readonly ModuleDefinition module;
            private readonly int token;

            internal AncestryKey(ModuleDefinition boundModule, int metadataToken)
            {
                module = boundModule;
                token = metadataToken;
            }

            public bool Equals(AncestryKey other)
            {
                return ReferenceEquals(module, other.module) && token == other.token;
            }

            public override bool Equals(object value)
            {
                return value is AncestryKey other && Equals(other);
            }

            public override int GetHashCode()
            {
                return unchecked(RuntimeHelpers.GetHashCode(module) * 397 ^ token);
            }
        }

        private static readonly Role[] Roles =
        {
            new Role("Item", ".ctor"),
            new Role("Item", ".ctor", "System.String", "System.Int32"),
            new Role("Item", "CheckAndInitBagItem"),
            new Role("Item", "set_durability", "System.Single"),
            new Role("SmartExpression", ".ctor"),
            new Role("GameRes", ".ctor"),
            new Role("GameRes", "set_durability", "System.Single"),
            new Role("QuestSystem", ".ctor"),
            new Role("AchievementsSystem", ".ctor"),
            new Role("SerializableGameMap", ".ctor"),
            new Role("CraftsInventory", ".ctor"),
            new Role("SavedDungeonsList", ".ctor"),
            new Role("SavedWorkersList", ".ctor"),
            new Role("PlayersTavernEngine", ".ctor"),
            new Role("DLCRefugees.RefugeeCampData", ".ctor"),
            new Role("DLCRefugees.RefugeeInfo", ".ctor", "System.String", "System.String"),
            new Role("GameLogics", ".ctor"),
            new Role("KnownNPCList", ".ctor"),
            new Role("LazyConsts", "get_VERSION"),
            new Role("SmartExpression", ".cctor"),
            new Role("LazyConsts", ".cctor"),
        };

        internal sealed class Image : IDisposable
        {
            internal readonly Assembly RuntimeAssembly;
            internal readonly string Path;
            internal readonly byte[] Bytes;
            internal readonly byte[] Hash;
            internal readonly long Length;
            internal readonly DateTime LastWriteUtc;
            internal readonly AssemblyDefinition Definition;
            internal readonly NativeBootstrapUnityLoaderProjectionSnapshot
                UnityProjection;
            internal readonly NativeBootstrapBackingContentSnapshot BackingContent;
            private readonly MemoryStream backingStream;
            private readonly IAssemblyResolver resolver;

            internal Image(Assembly runtimeAssembly, string path, byte[] bytes,
                byte[] hash, long length, DateTime lastWriteUtc,
                AssemblyDefinition definition, MemoryStream stream,
                IAssemblyResolver assemblyResolver,
                NativeBootstrapUnityLoaderProjectionSnapshot unityProjection = null,
                NativeBootstrapBackingContentSnapshot backingContent = null)
            {
                RuntimeAssembly = runtimeAssembly;
                Path = path;
                Bytes = bytes;
                Hash = hash;
                Length = length;
                LastWriteUtc = lastWriteUtc;
                Definition = definition;
                backingStream = stream;
                resolver = assemblyResolver;
                UnityProjection = unityProjection;
                BackingContent = backingContent ??
                    (unityProjection == null
                        ? NativeBootstrapBackingContentSnapshot.TryCreate(bytes,
                            hash, length)
                        : unityProjection.Receipt.BackingContent);
            }

            internal bool IsStable()
            {
                try
                {
                    if (UnityProjection != null)
                        return UnityProjection.IsCurrent(out _);
                    if (!string.Equals(System.IO.Path.GetFullPath(RuntimeAssembly.Location),
                            Path, StringComparison.Ordinal) ||
                        RuntimeAssembly.ManifestModule.ModuleVersionId !=
                            Definition.MainModule.Mvid)
                        return false;
                    if (BackingContent != null)
                        return BackingContent.IsFileCurrent(Path, Length, LastWriteUtc,
                            Hash);
                    var info = new FileInfo(Path);
                    info.Refresh();
                    if (!info.Exists || info.Length != Length ||
                        info.LastWriteTimeUtc != LastWriteUtc)
                        return false;
                    ReadAndHash(Path, out long currentLength,
                        out DateTime currentWriteUtc, out byte[] currentHash);
                    return currentLength == Length && currentWriteUtc == LastWriteUtc &&
                        BytesEqual(Hash, currentHash);
                }
                catch (Exception)
                {
                    return false;
                }
            }

            public void Dispose()
            {
                if (UnityProjection != null)
                    UnityProjection.Dispose();
                else
                {
                    Definition.Dispose();
                    resolver.Dispose();
                    backingStream.Dispose();
                }
            }
        }

        private sealed class ThrowingAssemblyResolver : IAssemblyResolver
        {
            public AssemblyDefinition Resolve(AssemblyNameReference name)
            {
                throw new InvalidOperationException("Cecil dependency resolution is forbidden");
            }

            public AssemblyDefinition Resolve(AssemblyNameReference name,
                ReaderParameters parameters)
            {
                throw new InvalidOperationException("Cecil dependency resolution is forbidden");
            }

            public void Dispose() { }
        }

        private sealed class Context
        {
            internal readonly Image Native;
            internal readonly Image Unity;
            internal readonly Assembly[] Loaded;
            internal readonly List<Image> Images;
            private readonly TypeLookupCache typeLookups = new TypeLookupCache();
            internal readonly Dictionary<AncestryKey, byte> AncestryStates =
                new Dictionary<AncestryKey, byte>();
            internal Context(Image native, Image unity, Assembly[] loaded,
                List<Image> images)
            {
                Native = native;
                Unity = unity;
                Loaded = loaded;
                Images = images;
            }

            internal TypeDefinition FindType(ModuleDefinition module, string fullName)
            {
                return typeLookups.Find(module, fullName);
            }

            internal bool TryGetLoaded(AssemblyNameReference reference,
                out Assembly assembly)
            {
                assembly = null;
                // The installed Unity image names mscorlib 2.0 while the
                // running game uses the already-loaded mscorlib 4 runtime.
                // Treat every mscorlib reference as a closed core-scope
                // mapping candidate so malformed identities cannot fall
                // through to ordinary exact-name binding.
                if (IsMscorlibReference(reference))
                    return TryMapCoreReference(reference, Loaded, out assembly);

                int count = 0;
                for (int index = 0; index < Loaded.Length; index++)
                {
                    if (SameIdentity(reference, Loaded[index].GetName()))
                    {
                        assembly = Loaded[index];
                        count++;
                    }
                }
                if (count == 1) return true;
                assembly = null;
                if (count > 1) return false;
                return TryMapFixtureFacade(reference, Loaded, out assembly);
            }

            internal bool TryGetImage(Assembly assembly, out Image image)
            {
                for (int index = 0; index < Images.Count; index++)
                {
                    if (ReferenceEquals(Images[index].RuntimeAssembly, assembly))
                    {
                        image = Images[index];
                        return true;
                    }
                }
                if (!TryReadImage(assembly, out image, out _)) return false;
                Images.Add(image);
                return true;
            }
        }

        internal sealed class TypeLookupCache
        {
            private readonly Dictionary<ModuleDefinition, Dictionary<string, TypeDefinition>>
                indexes = new Dictionary<ModuleDefinition, Dictionary<string, TypeDefinition>>(
                    ModuleDefinitionIdentityComparer.Instance);

            internal TypeDefinition Find(ModuleDefinition module, string fullName)
            {
                if (fullName == null) return null;
                if (!indexes.TryGetValue(module, out Dictionary<string, TypeDefinition> index))
                {
                    index = BuildTypeLookupIndex(module);
                    indexes.Add(module, index);
                }
                return index.TryGetValue(fullName, out TypeDefinition type) ? type : null;
            }
        }

        private sealed class ModuleDefinitionIdentityComparer :
            IEqualityComparer<ModuleDefinition>
        {
            internal static readonly ModuleDefinitionIdentityComparer Instance =
                new ModuleDefinitionIdentityComparer();

            public bool Equals(ModuleDefinition left, ModuleDefinition right)
            {
                return ReferenceEquals(left, right);
            }

            public int GetHashCode(ModuleDefinition module)
            {
                return RuntimeHelpers.GetHashCode(module);
            }
        }

        private static Dictionary<string, TypeDefinition> BuildTypeLookupIndex(
            ModuleDefinition module)
        {
            var index = new Dictionary<string, TypeDefinition>(StringComparer.Ordinal);
            for (int typeIndex = 0; typeIndex < module.Types.Count; typeIndex++)
                AddTypeToLookupIndex(module.Types[typeIndex], index);
            return index;
        }

        private static void AddTypeToLookupIndex(TypeDefinition type,
            Dictionary<string, TypeDefinition> index)
        {
            string name = NormalizeTypeName(type);
            if (index.ContainsKey(name))
                index[name] = null;
            else
                index.Add(name, type);
            for (int indexNested = 0; indexNested < type.NestedTypes.Count; indexNested++)
                AddTypeToLookupIndex(type.NestedTypes[indexNested], index);
        }

        internal static bool TryOpenAndValidate(Assembly nativeAssembly,
            out NativeBootstrapNativeConstructionMetadataSnapshot snapshot,
            out string error)
        {
            snapshot = null;
            error = "native backing metadata is unavailable or inconsistent";
            if (nativeAssembly == null) return false;

            var opened = new List<Image>();
            try
            {
                if (!TryReadImage(nativeAssembly, out Image nativeImage, out error))
                    return false;
                opened.Add(nativeImage);

                Assembly[] loaded = AppDomain.CurrentDomain.GetAssemblies();
                if (!TryFindUnityAssembly(nativeImage, loaded, out Assembly unityRuntime,
                        out error))
                    return false;
                Image unityImage;
                if (!TryReadImage(unityRuntime, out unityImage, out error))
                {
                    if (!IsExactUnityLoaderLocationAlias(unityRuntime, error) ||
                        !TryReadUnityProjection(nativeImage, unityRuntime, loaded,
                            out unityImage, out Image coreImage, out error))
                        return false;
                    opened.Add(coreImage);
                }
                opened.Add(unityImage);

                var context = new Context(nativeImage, unityImage, loaded, opened);
                if (!TryValidateWatchedSurface(context, out error))
                    return false;

                bool allImagesStable = true;
                for (int index = 0; index < opened.Count; index++)
                    if (!opened[index].IsStable()) allImagesStable = false;
                if (!allImagesStable)
                {
                    error = "a native, Unity, or admitted core backing image changed during preflight";
                    return false;
                }

                snapshot = new NativeBootstrapNativeConstructionMetadataSnapshot(
                    nativeAssembly, nativeImage, unityImage, opened);
                error = null;
                return true;
            }
            catch (Exception exception)
            {
                error = "bounded metadata preflight refused safely: " +
                    exception.GetType().FullName + ": " + exception.Message;
                return false;
            }
            finally
            {
                if (snapshot == null)
                {
                    for (int index = opened.Count - 1; index >= 0; index--)
                        opened[index].Dispose();
                }
            }
        }

        private static bool TryReadUnityProjection(Image nativeImage,
            Assembly unityRuntime, Assembly[] loadedAssemblies, out Image image,
            out Image coreImage, out string error)
        {
            image = null;
            coreImage = null;
            error = "exact trusted-loader Unity projection is unavailable";
            if (nativeImage == null || unityRuntime == null ||
                !string.Equals(nativeImage.RuntimeAssembly.GetName().Name,
                    "Assembly-CSharp", StringComparison.Ordinal)) return false;
            if (!NativeBootstrapUnityLoaderProjectionSnapshot.TryCreate(
                    nativeImage.Path, unityRuntime, loadedAssemblies,
                    out NativeBootstrapUnityLoaderProjectionSnapshot projection,
                    out coreImage, out error)) return false;

            image = new Image(unityRuntime, projection.Path, projection.RawBytes,
                projection.RawHash, projection.Length, projection.LastWriteUtc,
                projection.Definition, null, null, projection);
            error = null;
            return true;
        }

        private static bool IsExactUnityLoaderLocationAlias(Assembly unityRuntime,
            string strictReadError)
        {
            if (unityRuntime == null ||
                !string.Equals(strictReadError,
                    "loaded module path does not match its assembly backing path",
                    StringComparison.Ordinal)) return false;
            try
            {
                Module module = unityRuntime.ManifestModule;
                string location = unityRuntime.Location;
                string modulePath = module.FullyQualifiedName;
                AssemblyName identity = unityRuntime.GetName();
                return !unityRuntime.IsDynamic &&
                    string.Equals(identity.Name, "UnityEngine.CoreModule",
                        StringComparison.Ordinal) &&
                    identity.Version == new Version(0, 0, 0, 0) &&
                    NativeBootstrapInstalledImageProfiles.TryGetUnityCorePin(
                        module.ModuleVersionId, out _, out _) &&
                    string.Equals(module.ScopeName, "UnityEngine.CoreModule.dll",
                        StringComparison.Ordinal) &&
                    !string.IsNullOrEmpty(location) &&
                    string.Equals(System.IO.Path.GetFileName(location),
                        "UnityEngine.CoreModule.dll", StringComparison.Ordinal) &&
                    !string.IsNullOrEmpty(modulePath) &&
                    modulePath.StartsWith("data-", StringComparison.Ordinal) &&
                    !string.Equals(System.IO.Path.GetFullPath(location),
                        System.IO.Path.GetFullPath(modulePath),
                        StringComparison.Ordinal) &&
                    File.Exists(location);
            }
            catch (Exception)
            {
                return false;
            }
        }

        internal static bool TryReadImage(Assembly assembly, out Image image,
            out string error)
        {
            image = null;
            error = "loaded assembly has no stable file-backed metadata image";
            if (assembly == null || assembly.IsDynamic) return false;
            string path;
            Guid loadedMvid;
            AssemblyName loadedName;
            try
            {
                if (string.IsNullOrEmpty(assembly.Location)) return false;
                path = System.IO.Path.GetFullPath(assembly.Location);
                string modulePath = assembly.ManifestModule.FullyQualifiedName;
                if (string.IsNullOrEmpty(modulePath) ||
                    !string.Equals(System.IO.Path.GetFullPath(modulePath), path,
                        StringComparison.Ordinal))
                {
                    error = "loaded module path does not match its assembly backing path";
                    return false;
                }
                loadedMvid = assembly.ManifestModule.ModuleVersionId;
                loadedName = assembly.GetName();
            }
            catch (Exception)
            {
                return false;
            }

            FileInfo info = new FileInfo(path);
            info.Refresh();
            if (!info.Exists || info.Length <= 0 || info.Length > MaximumImageBytes)
                return false;
            byte[] bytes;
            byte[] hash;
            long length;
            DateTime lastWriteUtc;
            try
            {
                bytes = ReadAndHash(path, out length, out lastWriteUtc,
                    out hash);
            }
            catch (Exception)
            {
                return false;
            }
            if (length != info.Length || lastWriteUtc != info.LastWriteTimeUtc)
                return false;

            var resolver = new ThrowingAssemblyResolver();
            AssemblyDefinition definition;
            var stream = new MemoryStream(bytes, false);
            try
            {
                definition = AssemblyDefinition.ReadAssembly(stream,
                    new ReaderParameters
                    {
                        AssemblyResolver = resolver,
                        InMemory = true,
                        ReadSymbols = false,
                        ReadingMode = ReadingMode.Deferred,
                    });
            }
            catch (Exception)
            {
                stream.Dispose();
                resolver.Dispose();
                return false;
            }

            if (definition.Modules.Count != 1 || definition.MainModule == null)
            {
                definition.Dispose();
                stream.Dispose();
                resolver.Dispose();
                error = "backing image has no unique managed module";
                return false;
            }
            if (definition.MainModule.Mvid != loadedMvid)
            {
                definition.Dispose();
                stream.Dispose();
                resolver.Dispose();
                error = "backing image MVID does not match the loaded module";
                return false;
            }
            if (!SameIdentity(definition.Name, loadedName))
            {
                definition.Dispose();
                stream.Dispose();
                resolver.Dispose();
                error = "backing image assembly identity does not match the loaded assembly";
                return false;
            }
            if (!string.Equals(definition.MainModule.Name,
                    assembly.ManifestModule.Name, StringComparison.Ordinal))
            {
                definition.Dispose();
                stream.Dispose();
                resolver.Dispose();
                error = "backing image module name does not match the loaded module";
                return false;
            }

            image = new Image(assembly, path, bytes, hash, length, lastWriteUtc,
                definition, stream, resolver);
            error = null;
            return true;
        }

        private static byte[] ReadAndHash(string path, out long length,
            out DateTime lastWriteUtc)
        {
            return ReadAndHash(path, out length, out lastWriteUtc, out _);
        }

        private static byte[] ReadAndHash(string path, out long length,
            out DateTime lastWriteUtc, out byte[] hash)
        {
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                       FileShare.Read))
            {
                length = stream.Length;
                if (length <= 0 || length > MaximumImageBytes)
                    throw new InvalidDataException("metadata image size is outside the bound");
                byte[] bytes = new byte[checked((int)length)];
                int offset = 0;
                while (offset < bytes.Length)
                {
                    int read = stream.Read(bytes, offset, bytes.Length - offset);
                    if (read <= 0) throw new EndOfStreamException();
                    offset += read;
                }
                if (stream.ReadByte() != -1) throw new IOException("metadata image grew while read");
                FileInfo info = new FileInfo(path);
                info.Refresh();
                if (!info.Exists || info.Length != length)
                    throw new IOException("metadata image changed while read");
                lastWriteUtc = info.LastWriteTimeUtc;
                using (SHA256 sha = SHA256.Create())
                    hash = sha.ComputeHash(bytes);
                return bytes;
            }
        }

        private static bool TryFindUnityAssembly(Image nativeImage,
            Assembly[] loaded, out Assembly unityAssembly, out string error)
        {
            unityAssembly = null;
            error = "exact referenced UnityEngine.CoreModule is not uniquely loaded";
            AssemblyNameReference exactReference = null;
            int refCount = 0;
            for (int index = 0; index < nativeImage.Definition.MainModule.AssemblyReferences.Count;
                 index++)
            {
                AssemblyNameReference reference = nativeImage.Definition.MainModule.AssemblyReferences[index];
                if (!string.Equals(reference.Name, "UnityEngine.CoreModule",
                        StringComparison.Ordinal))
                    continue;
                exactReference = reference;
                refCount++;
            }
            if (refCount != 1 || exactReference == null) return false;

            int loadedCount = 0;
            for (int index = 0; index < loaded.Length; index++)
            {
                if (!SameIdentity(exactReference, loaded[index].GetName())) continue;
                unityAssembly = loaded[index];
                loadedCount++;
            }
            if (loadedCount != 1 || unityAssembly == null ||
                ReferenceEquals(unityAssembly, nativeImage.RuntimeAssembly))
            {
                unityAssembly = null;
                return false;
            }
            return true;
        }

        private static bool TryValidateWatchedSurface(Context context,
            out string error)
        {
            ModuleDefinition native = context.Native.Definition.MainModule;
            error = "a watched native construction type is absent or forwarded";
            var watched = new HashSet<string>(NativeTypeNames, StringComparer.Ordinal);
            string[] unityStructuralTypes = GetUnityStructuralTypeNames(context);
            if (!HasNoForwarder(native, watched) ||
                !HasNoForwarder(context.Unity.Definition.MainModule,
                    new HashSet<string>(unityStructuralTypes,
                        StringComparer.Ordinal)))
            {
                error = "a watched native or Unity type is forwarded";
                return false;
            }

            if (!TryValidateUnityStructuralSurface(context, unityStructuralTypes,
                    out error))
                return false;

            for (int index = 0; index < NativeTypeNames.Length; index++)
            {
                TypeDefinition type = context.FindType(native, NativeTypeNames[index]);
                if (type == null)
                {
                    error = "native metadata does not define " + NativeTypeNames[index];
                    return false;
                }
                if (!TryCheckNativeTypeCategory(type, out error) ||
                    !TryCheckTypeDefinitionAncestry(type, context, 0, false, out error))
                    return false;
            }

            TypeDefinition item = context.FindType(native, "Item");
            int serializationInterfaceCount = 0;
            for (int index = 0; index < item.Interfaces.Count; index++)
            {
                TypeReference interfaceType = item.Interfaces[index].InterfaceType;
                if (NormalizeTypeName(interfaceType) ==
                        "UnityEngine.ISerializationCallbackReceiver" &&
                    IsUnityScope(interfaceType, context))
                    serializationInterfaceCount++;
            }
            if (serializationInterfaceCount != 1)
            {
                error = "Item does not implement the exact Unity serialization interface";
                return false;
            }

            for (int index = 0; index < Roles.Length; index++)
            {
                Role role = Roles[index];
                TypeDefinition type = context.FindType(native, role.TypeName);
                if (type == null)
                {
                    error = "native metadata does not define exact role " + role.TypeName +
                        "::" + role.MethodName;
                    return false;
                }

                MethodDefinition method = null;
                int candidates = 0;
                for (int methodIndex = 0; methodIndex < type.Methods.Count; methodIndex++)
                {
                    MethodDefinition candidate = type.Methods[methodIndex];
                    if (candidate.Name != role.MethodName ||
                        candidate.Parameters.Count != role.Parameters.Length)
                        continue;
                    candidates++;
                    if (!TryCheckMethodSignature(candidate, context, out error))
                        return false;
                    method = candidate;
                }
                if (candidates != 1 || method == null || !method.HasBody)
                {
                    error = "native metadata does not define exact role " + role.TypeName +
                        "::" + role.MethodName;
                    return false;
                }
                if (!TryFindRole(type, role, out MethodDefinition exactMethod) ||
                    !ReferenceEquals(method, exactMethod))
                {
                    error = "native role signature or owner identity changed for " +
                        role.TypeName + "::" + role.MethodName;
                    return false;
                }
                if (!TryCheckMethodBody(method, context, out error))
                    return false;
            }

            if (!TryCheckUnityLeaf(context, "UnityEngine.Vector2", ".ctor",
                    new[] { "System.Single", "System.Single" }, out error) ||
                !TryCheckUnityLeaf(context, "UnityEngine.Mathf", "Clamp01",
                    new[] { "System.Single" }, out error))
            {
                if (string.IsNullOrEmpty(error))
                    error = "Unity metadata does not directly define the two trusted scalar leaves";
                return false;
            }

            error = null;
            return true;
        }

        private static bool TryValidateUnityStructuralSurface(Context context,
            string[] structuralTypes, out string error)
        {
            for (int index = 0; index < structuralTypes.Length; index++)
            {
                TypeDefinition type = context.FindType(context.Unity.Definition.MainModule,
                    structuralTypes[index]);
                if (type == null)
                {
                    error = "exact Unity structural type is absent: " +
                        structuralTypes[index];
                    return false;
                }
                if (!TryCheckTypeDefinitionAncestry(type, context, 0, false,
                        out error))
                    return false;
            }
            error = null;
            return true;
        }

        private static bool TryCheckNativeTypeCategory(TypeDefinition type,
            out string error)
        {
            string name = NormalizeTypeName(type);
            if ((name == "SerializableWGO" ||
                 name == "MobSpawner+SerializableSpawner") && !type.IsValueType)
            {
                error = "native structural type category changed: " + name;
                return false;
            }
            error = null;
            return true;
        }

        private static bool TryCheckTypeDefinitionAncestry(TypeDefinition type,
            Context context, int depth, bool allowActiveGenericArgument,
            out string error)
        {
            error = "native or Unity type ancestry exceeds the reviewed bound";
            if (type == null || depth > MaximumAncestryDepth) return false;
            if (type.GenericParameters.Count != 0)
            {
                error = "generic native or Unity structural definitions are unsupported";
                return false;
            }
            ModuleDefinition module = type.Module;
            bool nativeModule = ReferenceEquals(module,
                context.Native.Definition.MainModule);
            bool unityModule = ReferenceEquals(module,
                context.Unity.Definition.MainModule);
            if (!nativeModule && !unityModule)
            {
                error = "type ancestry escaped the bound native and Unity modules";
                return false;
            }
            if (unityModule && !IsUnityStructuralTypeName(
                    NormalizeTypeName(type), context))
            {
                error = "Unity type ancestry reached an unapproved structural identity";
                return false;
            }

            var key = new AncestryKey(module, type.MetadataToken.ToInt32());
            if (context.AncestryStates.TryGetValue(key, out byte state))
            {
                if (state == 2 || allowActiveGenericArgument && state == 1)
                {
                    error = null;
                    return true;
                }
                error = "native or Unity type ancestry contains a cycle";
                return false;
            }
            if (context.AncestryStates.Count >= MaximumAncestryNodes)
            {
                error = "native or Unity type ancestry exceeds the reviewed node bound";
                return false;
            }

            context.AncestryStates.Add(key, 1);
            if (unityModule && !TryCheckUnityTypeShape(type, context, depth,
                    out error))
            {
                context.AncestryStates.Remove(key);
                return false;
            }
            if (type.BaseType != null &&
                !TryCheckTypeReference(type.BaseType, context, depth, false,
                    false, out error))
            {
                context.AncestryStates.Remove(key);
                return false;
            }
            for (int index = 0; index < type.Interfaces.Count; index++)
            {
                TypeReference interfaceType = type.Interfaces[index].InterfaceType;
                bool unityValueTypePosition = unityModule &&
                    IsUnityStructuralValueTypeName(NormalizeTypeName(type), context);
                if (!TryCheckTypeReference(interfaceType, context, depth,
                        unityValueTypePosition, false, out error))
                {
                    context.AncestryStates.Remove(key);
                    return false;
                }
            }

            context.AncestryStates[key] = 2;
            error = null;
            return true;
        }

        private static bool TryCheckUnityTypeShape(TypeDefinition type,
            Context context, int depth, out string error)
        {
            string name = NormalizeTypeName(type);
            string expectedBase = null;
            switch (name)
            {
                case "UnityEngine.ISerializationCallbackReceiver":
                    if (!type.IsInterface || type.BaseType != null ||
                        type.Interfaces.Count != 0)
                    {
                        error = "Unity serialization interface structural shape changed";
                        return false;
                    }
                    error = null;
                    return true;
                case "UnityEngine.MonoBehaviour":
                    expectedBase = "UnityEngine.Behaviour";
                    break;
                case "UnityEngine.Behaviour":
                    expectedBase = "UnityEngine.Component";
                    break;
                case "UnityEngine.Component":
                    expectedBase = "UnityEngine.Object";
                    break;
                case "UnityEngine.Object":
                    expectedBase = "System.Object";
                    break;
                case "UnityEngine.Vector2":
                case "UnityEngine.Vector3":
                case "UnityEngine.Quaternion":
                    expectedBase = "System.ValueType";
                    break;
                case "UnityEngine.Mathf":
                    expectedBase = "System.ValueType";
                    break;
                default:
                    error = "Unity type ancestry reached an unapproved structural identity";
                    return false;
            }

            if (type.BaseType == null ||
                !string.Equals(NormalizeTypeName(type.BaseType), expectedBase,
                    StringComparison.Ordinal))
            {
                error = "Unity structural base changed for " + name;
                return false;
            }

            if (IsUnityStructuralValueTypeName(name, context))
            {
                for (int index = 0; index < type.Interfaces.Count; index++)
                {
                    TypeReference interfaceType = type.Interfaces[index].InterfaceType;
                    bool supported = NormalizeTypeName(interfaceType) ==
                            "System.IFormattable" ||
                        IsExactUnityEquatable(interfaceType, context);
                    if (!supported)
                    {
                        error = name + " has an unapproved structural interface";
                        return false;
                    }
                }
            }
            error = null;
            return true;
        }

        private static bool IsExactUnityEquatable(TypeReference reference,
            Context context)
        {
            if (!(reference is GenericInstanceType generic) ||
                NormalizeTypeName(generic.ElementType) != "System.IEquatable`1" ||
                generic.GenericArguments.Count != 1 ||
                !IsExactUnityStructuralValueTypeReference(
                    generic.GenericArguments[0], context) ||
                !(generic.ElementType.Scope is AssemblyNameReference coreScope))
                return false;
            return IsCoreAssemblyReference(coreScope, context);
        }

        private static bool IsExactUnityStructuralValueTypeReference(
            TypeReference reference,
            Context context)
        {
            if (reference == null || !IsUnityStructuralValueTypeName(
                    NormalizeTypeName(reference), context))
                return false;
            ModuleDefinition module = context.Unity.Definition.MainModule;
            TypeDefinition exact = context.FindType(module,
                NormalizeTypeName(reference));
            if (exact == null) return false;
            if (reference is TypeDefinition definition)
                return ReferenceEquals(definition.Module, module) &&
                    ReferenceEquals(definition, exact);
            if (ReferenceEquals(reference.Scope, module))
                return ReferenceEquals(context.FindType(module, "UnityEngine.Vector2"), exact);
            return reference.Scope is AssemblyNameReference assembly &&
                SameIdentity(assembly, context.Unity.Definition.Name);
        }

        private static bool IsUnityStructuralValueTypeName(string name,
            Context context)
        {
            return string.Equals(name, "UnityEngine.Vector2",
                    StringComparison.Ordinal) ||
                context.Unity.UnityProjection != null &&
                    (string.Equals(name, "UnityEngine.Vector3",
                         StringComparison.Ordinal) ||
                     string.Equals(name, "UnityEngine.Quaternion",
                         StringComparison.Ordinal));
        }

        private static bool TryFindRole(TypeDefinition type, Role role,
            out MethodDefinition method)
        {
            method = null;
            int matches = 0;
            for (int index = 0; index < type.Methods.Count; index++)
            {
                MethodDefinition candidate = type.Methods[index];
                if (!string.Equals(candidate.Name, role.MethodName, StringComparison.Ordinal) ||
                    candidate.Parameters.Count != role.Parameters.Length)
                    continue;
                bool signatureMatches = true;
                for (int parameterIndex = 0; parameterIndex < role.Parameters.Length;
                     parameterIndex++)
                {
                    if (!string.Equals(NormalizeTypeName(candidate.Parameters[parameterIndex].ParameterType),
                            role.Parameters[parameterIndex], StringComparison.Ordinal))
                    {
                        signatureMatches = false;
                        break;
                    }
                }
                if (!signatureMatches) continue;
                method = candidate;
                matches++;
            }
            return matches == 1 && method != null && method.HasBody;
        }

        private static bool TryCheckMethodSignature(MethodReference method,
            Context context, out string error)
        {
            if (!TryCheckTypeReference(method.ReturnType, context, out error)) return false;
            for (int index = 0; index < method.Parameters.Count; index++)
                if (!TryCheckTypeReference(method.Parameters[index].ParameterType,
                        context, out error))
                    return false;
            return true;
        }

        private static bool TryCheckMethodBody(MethodDefinition method,
            Context context, out string error)
        {
            error = "watched method body has an unsupported or foreign metadata operand";
            if (!method.HasBody) return false;
            for (int localIndex = 0; localIndex < method.Body.Variables.Count; localIndex++)
                if (!TryCheckTypeReference(method.Body.Variables[localIndex].VariableType,
                        context, out error))
                    return false;
            for (int index = 0; index < method.Body.Instructions.Count; index++)
            {
                object operand = method.Body.Instructions[index].Operand;
                if (operand == null || operand is string || operand is byte ||
                    operand is sbyte || operand is short || operand is ushort ||
                    operand is int || operand is long || operand is float ||
                    operand is double || operand is Instruction ||
                    operand is Instruction[] || operand is VariableDefinition ||
                    operand is ParameterDefinition)
                    continue;
                if (operand is TypeReference type)
                {
                    if (!TryCheckTypeReference(type, context, out error)) return false;
                }
                else if (operand is MethodReference methodReference)
                {
                    if (!TryCheckMethodReference(methodReference, method, context,
                            out error))
                        return false;
                }
                else if (operand is FieldReference fieldReference)
                {
                    if (!TryCheckFieldReference(fieldReference, context, out error))
                        return false;
                }
                else if (operand is CallSite callSite)
                {
                    if (!TryCheckTypeReference(callSite.ReturnType, context, out error))
                        return false;
                    for (int parameterIndex = 0; parameterIndex < callSite.Parameters.Count;
                         parameterIndex++)
                        if (!TryCheckTypeReference(callSite.Parameters[parameterIndex].ParameterType,
                                context, out error))
                            return false;
                }
                else
                {
                    return false;
                }
            }
            error = null;
            return true;
        }

        private static bool TryCheckMethodReference(MethodReference method,
            MethodDefinition caller, Context context, out string error)
        {
            if (!TryCheckTypeReference(method.DeclaringType, context, out error) ||
                !TryCheckMethodSignature(method, context, out error))
                return false;

            if (IsNativeScope(method.DeclaringType, context))
            {
                bool allowedNative = IsRoleMethodReference(method, context) ||
                    IsInactiveItemBagBranchReference(method, caller);
                error = allowedNative ? null :
                    "native method reference is outside the executed closure and reviewed inactive branch";
                return allowedNative;
            }

            string owner = method.DeclaringType is GenericInstanceType closedDeclaringType ?
                NormalizeTypeName(closedDeclaringType.ElementType) :
                NormalizeTypeName(method.DeclaringType);
            bool allowed = owner == "System.Object" && method.Name == ".ctor" &&
                    method.Parameters.Count == 0 ||
                owner == "System.String" && method.Name == "IsNullOrEmpty" &&
                    method.Parameters.Count == 1 ||
                owner == "System.String" && method.Name == "op_Equality" &&
                    method.Parameters.Count == 2 ||
                owner == "System.Collections.Generic.List`1" && method.Name == ".ctor" &&
                    method.Parameters.Count == 0 ||
                owner == "System.Collections.Generic.List`1" && method.Name == "Add" &&
                    method.Parameters.Count == 1 ||
                owner == "System.Collections.Generic.Dictionary`2" && method.Name == ".ctor" &&
                    method.Parameters.Count == 0 ||
                owner == "System.Collections.Generic.Dictionary`2" && method.Name == "Add" &&
                    method.Parameters.Count == 2;

            if (IsUnityScope(method.DeclaringType, context))
                allowed = owner == "UnityEngine.Vector2" && method.Name == ".ctor" &&
                        method.Parameters.Count == 2 ||
                    owner == "UnityEngine.Mathf" && method.Name == "Clamp01" &&
                        method.Parameters.Count == 1;

            error = allowed ? null : "external method reference " + owner + "::" +
                method.Name + " is outside the finite leaf set";
            return allowed;
        }

        private static bool IsRoleMethodReference(MethodReference reference,
            Context context)
        {
            string owner = NormalizeTypeName(reference.DeclaringType);
            for (int index = 0; index < Roles.Length; index++)
            {
                Role role = Roles[index];
                if (owner != role.TypeName || reference.Name != role.MethodName ||
                    reference.Parameters.Count != role.Parameters.Length)
                    continue;
                TypeDefinition type = context.FindType(context.Native.Definition.MainModule,
                    role.TypeName);
                if (type == null || !TryFindRole(type, role, out MethodDefinition target) ||
                    !SameMethodSignature(reference, target))
                    continue;
                return true;
            }
            return false;
        }

        private static bool IsInactiveItemBagBranchReference(MethodReference reference,
            MethodDefinition caller)
        {
            if (caller == null || NormalizeTypeName(caller.DeclaringType) != "Item" ||
                caller.Name != "CheckAndInitBagItem" || caller.Parameters.Count != 0 ||
                NormalizeTypeName(caller.ReturnType) != "System.Boolean" ||
                caller.GenericParameters.Count != 0 || reference.HasThis != caller.HasThis ||
                reference.ExplicitThis || reference.CallingConvention !=
                    MethodCallingConvention.Default || reference.GenericParameters.Count != 0)
                return false;

            if (NormalizeTypeName(reference.DeclaringType) != "Item") return false;
            if (reference.Name == "get_definition")
                return NormalizeTypeName(reference.ReturnType) == "ItemDefinition" &&
                    reference.Parameters.Count == 0;
            if (reference.Name == "set_inventory_size")
                return NormalizeTypeName(reference.ReturnType) == "System.Void" &&
                    reference.Parameters.Count == 1 &&
                    NormalizeTypeName(reference.Parameters[0].ParameterType) == "System.Int32";
            return false;
        }

        private static bool SameMethodSignature(MethodReference reference,
            MethodDefinition definition)
        {
            if (reference.HasThis != definition.HasThis ||
                reference.ExplicitThis != definition.ExplicitThis ||
                reference.CallingConvention != definition.CallingConvention ||
                reference.GenericParameters.Count != 0 ||
                definition.GenericParameters.Count != 0 ||
                NormalizeTypeName(reference.ReturnType) !=
                    NormalizeTypeName(definition.ReturnType) ||
                reference.Parameters.Count != definition.Parameters.Count)
                return false;
            for (int index = 0; index < reference.Parameters.Count; index++)
                if (NormalizeTypeName(reference.Parameters[index].ParameterType) !=
                    NormalizeTypeName(definition.Parameters[index].ParameterType))
                    return false;
            return true;
        }

        private static bool TryCheckFieldReference(FieldReference field,
            Context context, out string error)
        {
            if (!TryCheckTypeReference(field.DeclaringType, context, out error) ||
                !TryCheckTypeReference(field.FieldType, context, out error))
                return false;
            if (IsNativeScope(field.DeclaringType, context))
            {
                error = null;
                return true;
            }
            bool allowed = IsCoreScope(field.DeclaringType, context) &&
                NormalizeTypeName(field.DeclaringType) == "System.String" &&
                field.Name == "Empty" && NormalizeTypeName(field.FieldType) == "System.String";
            error = allowed ? null : "external field reference is outside the finite leaf set";
            return allowed;
        }

        private static bool TryCheckTypeReference(TypeReference type, Context context,
            out string error)
        {
            return TryCheckTypeReference(type, context, 0, false, false,
                out error);
        }

        private static bool TryCheckTypeReference(TypeReference type, Context context,
            int depth, bool vector2StructuralPosition,
            bool allowActiveGenericArgument, out string error)
        {
            error = "type signature uses an unsupported or unbound metadata scope";
            if (type == null)
            {
                error = null;
                return true;
            }
            if (type is RequiredModifierType required)
            {
                if (!TryCheckTypeReference(required.ModifierType, context, depth,
                        false, false, out error) ||
                    !TryCheckTypeReference(required.ElementType, context, depth,
                        false, false, out error))
                    return false;
                error = "required custom modifiers are outside the closed signature set";
                return false;
            }
            if (type is OptionalModifierType optional)
            {
                if (!TryCheckTypeReference(optional.ModifierType, context, depth,
                        false, false, out error) ||
                    !TryCheckTypeReference(optional.ElementType, context, depth,
                        false, false, out error))
                    return false;
                error = "optional custom modifiers are outside the closed signature set";
                return false;
            }
            if (type is GenericInstanceType genericInstance)
            {
                if (NormalizeTypeName(genericInstance.ElementType) ==
                    "System.IEquatable`1")
                {
                    if (!vector2StructuralPosition ||
                        !IsExactUnityEquatable(genericInstance, context))
                    {
                        error = "IEquatable is allowed only as exact Unity value-type structural metadata";
                        return false;
                    }
                    return TryCheckTypeReference(genericInstance.ElementType, context,
                        depth, true, false, out error);
                }
                if (!TryCheckTypeReference(genericInstance.ElementType, context,
                        depth, false, false, out error))
                    return false;
                for (int index = 0; index < genericInstance.GenericArguments.Count; index++)
                    if (!TryCheckTypeReference(genericInstance.GenericArguments[index],
                            context, depth, false, true, out error))
                        return false;
                return true;
            }
            if (type is GenericParameter genericParameter)
            {
                if (genericParameter.Owner is TypeReference owner &&
                    IsAllowedCoreTypeName(NormalizeTypeName(owner)) &&
                    (NormalizeTypeName(owner) == "System.Collections.Generic.List`1" ||
                     NormalizeTypeName(owner) == "System.Collections.Generic.Dictionary`2"))
                {
                    error = null;
                    return true;
                }
                return false;
            }
            if (type is TypeSpecification specification)
            {
                if (type is FunctionPointerType) return false;
                return TryCheckTypeReference(specification.ElementType, context, depth,
                    false, false, out error);
            }

            string typeName = NormalizeTypeName(type);
            if (type.Scope is ModuleDefinition moduleScope)
            {
                TypeDefinition local = ReferenceEquals(moduleScope,
                        context.Native.Definition.MainModule) ?
                    context.FindType(context.Native.Definition.MainModule, typeName) :
                    ReferenceEquals(moduleScope, context.Unity.Definition.MainModule) ?
                    context.FindType(context.Unity.Definition.MainModule, typeName) : null;
                if (local == null)
                {
                    error = "metadata type scope is not a direct bound definition";
                    return false;
                }
                return TryCheckTypeDefinitionAncestry(local, context, depth + 1,
                    allowActiveGenericArgument, out error);
            }
            if (type.Scope is ModuleReference moduleReference)
            {
                bool local = string.Equals(moduleReference.Name,
                    context.Native.Definition.MainModule.Name, StringComparison.Ordinal) &&
                    context.FindType(context.Native.Definition.MainModule, typeName) != null;
                if (!local)
                {
                    error = "module reference is not the bound native module";
                    return false;
                }
                return TryCheckTypeDefinitionAncestry(
                    context.FindType(context.Native.Definition.MainModule, typeName), context,
                    depth + 1, allowActiveGenericArgument, out error);
            }
            if (type.Scope is TypeReference declaringType)
            {
                if (!TryCheckTypeReference(declaringType, context, depth, false,
                        false, out error)) return false;
                bool nestedNative = IsNativeScope(declaringType, context);
                bool nestedUnity = IsUnityScope(declaringType, context);
                TypeDefinition nested = nestedNative ?
                    context.FindType(context.Native.Definition.MainModule, typeName) :
                    nestedUnity ? context.FindType(context.Unity.Definition.MainModule,
                        typeName) : null;
                if (nested == null)
                {
                    error = "nested metadata type is absent from its bound module";
                    return false;
                }
                return TryCheckTypeDefinitionAncestry(nested, context, depth + 1,
                    allowActiveGenericArgument, out error);
            }
            if (!(type.Scope is AssemblyNameReference assemblyReference)) return false;

            if (SameIdentity(assemblyReference, context.Native.Definition.Name))
            {
                TypeDefinition local = context.FindType(context.Native.Definition.MainModule,
                    typeName);
                if (local == null)
                {
                    error = "self-scoped type is absent from the bound module";
                    return false;
                }
                return TryCheckTypeDefinitionAncestry(local, context, depth + 1,
                    allowActiveGenericArgument, out error);
            }
            if (SameIdentity(assemblyReference, context.Unity.Definition.Name))
            {
                TypeDefinition direct = IsUnityStructuralTypeName(typeName, context) ?
                    context.FindType(context.Unity.Definition.MainModule, typeName) : null;
                if (direct == null)
                {
                    error = "Unity scope is not one of the direct reviewed metadata identities";
                    return false;
                }
                return TryCheckTypeDefinitionAncestry(direct, context, depth + 1,
                    allowActiveGenericArgument, out error);
            }

            if ((typeName == "System.IEquatable`1" ||
                 typeName == "System.IFormattable") &&
                !vector2StructuralPosition)
            {
                error = "Vector2 structural interface is outside its reviewed metadata position";
                return false;
            }
            if (!IsAllowedCoreTypeName(typeName) ||
                !IsCoreAssemblyReference(assemblyReference, context))
            {
                error = "type " + typeName + " uses unapproved scope " +
                    assemblyReference.FullName;
                return false;
            }
            if (!context.TryGetLoaded(assemblyReference, out Assembly runtimeAssembly))
            {
                error = "core facade is not uniquely bound to an approved loaded assembly";
                return false;
            }
            if (!context.TryGetImage(runtimeAssembly, out Image runtimeImage))
            {
                error = "core facade backing metadata is unavailable";
                return false;
            }
            if (context.FindType(runtimeImage.Definition.MainModule, typeName) != null)
            {
                error = null;
                return true;
            }

            if (IsApprovedFixtureForwarder(assemblyReference, typeName, context) &&
                TryCheckForwarder(runtimeImage.Definition.MainModule, typeName,
                    context, out error))
                return true;
            error = "core type " + typeName + " from " + assemblyReference.FullName +
                " is not defined directly or through the exact approved forwarder";
            return false;
        }

        private static bool IsCoreAssemblyReference(AssemblyNameReference reference,
            Context context)
        {
            if (IsMscorlibReference(reference))
            {
                return TryMapCoreReference(reference, context.Loaded, out _);
            }
#if NATIVE_CONSTRUCTION_FIXTURE
            return IsExact(reference, "System.Runtime", "8.0.0.0",
                       "b03f5f7f11d50a3a") ||
                IsExact(reference, "System.Collections", "8.0.0.0",
                    "b03f5f7f11d50a3a") ||
                IsExact(reference, "System.Runtime", "9.0.0.0",
                    "b03f5f7f11d50a3a") ||
                IsExact(reference, "System.Collections", "9.0.0.0",
                    "b03f5f7f11d50a3a") ||
                IsExact(reference, "System.Private.CoreLib", "8.0.0.0",
                    "7cec85d7bea7798e") ||
                IsExact(reference, "System.Private.CoreLib", "9.0.0.0",
                    "7cec85d7bea7798e");
#else
            return false;
#endif
        }

        /// <summary>
        /// Maps only the exact shipped CLR core identity and the exact legacy
        /// Unity mscorlib facade to the unique already-loaded runtime core.
        /// It never loads or resolves an assembly. A separately loaded legacy
        /// alias or any duplicate/counterfeit mscorlib identity closes this
        /// mapping rather than being treated as another candidate.
        /// </summary>
        internal static bool TryMapCoreReference(AssemblyNameReference reference,
            Assembly[] loaded, out Assembly assembly)
        {
            assembly = null;
            if (!IsMscorlibReference(reference) || loaded == null ||
                (reference.Attributes & AssemblyAttributes.PublicKey) != 0)
                return false;

            Assembly runtimeCore = typeof(object).Assembly;
            AssemblyName runtimeIdentity;
            try { runtimeIdentity = runtimeCore.GetName(); }
            catch (Exception) { return false; }
            if (!IsExact(runtimeIdentity, "mscorlib", "4.0.0.0",
                    "b77a5c561934e089"))
                return false;

            int namedCoreCount = 0;
            int exactRuntimeCount = 0;
            Assembly exactRuntime = null;
            for (int index = 0; index < loaded.Length; index++)
            {
                Assembly candidate = loaded[index];
                if (candidate == null) continue;
                AssemblyName candidateName;
                try { candidateName = candidate.GetName(); }
                catch (Exception) { return false; }
                if (!string.Equals(candidateName.Name, "mscorlib",
                        StringComparison.Ordinal))
                    continue;
                namedCoreCount++;
                if (IsExact(candidateName, "mscorlib", "4.0.0.0",
                        "b77a5c561934e089"))
                {
                    exactRuntime = candidate;
                    exactRuntimeCount++;
                }
            }

            if (namedCoreCount != 1 || exactRuntimeCount != 1 ||
                !ReferenceEquals(exactRuntime, runtimeCore) ||
                !SameIdentity(runtimeIdentity, exactRuntime.GetName()))
                return false;

            bool exactCurrentReference = IsExact(reference,
                "mscorlib", "4.0.0.0", "b77a5c561934e089") &&
                SameIdentity(reference, runtimeIdentity);
            bool exactLegacyUnityAlias = IsExact(reference,
                "mscorlib", "2.0.0.0", "b77a5c561934e089");
            if (!exactCurrentReference && !exactLegacyUnityAlias)
                return false;

            assembly = runtimeCore;
            return true;
        }

        private static bool IsMscorlibReference(AssemblyNameReference reference)
        {
            return reference != null && string.Equals(reference.Name, "mscorlib",
                StringComparison.Ordinal);
        }

        private static bool IsApprovedFixtureForwarder(AssemblyNameReference reference,
            string typeName, Context context)
        {
#if NATIVE_CONSTRUCTION_FIXTURE
            bool exactFixtureFacade =
                IsExact(reference, "System.Runtime", "8.0.0.0",
                    "b03f5f7f11d50a3a") ||
                IsExact(reference, "System.Runtime", "9.0.0.0",
                    "b03f5f7f11d50a3a") ||
                IsExact(reference, "System.Collections", "8.0.0.0",
                    "b03f5f7f11d50a3a") ||
                IsExact(reference, "System.Collections", "9.0.0.0",
                    "b03f5f7f11d50a3a");
            bool runtimeForwarder = reference.Name == "System.Runtime" &&
                (typeName == "System.Void" || typeName == "System.Boolean" ||
                 typeName == "System.Int32" || typeName == "System.Int64" ||
                 typeName == "System.Single" || typeName == "System.String" ||
                 typeName == "System.ValueType" || typeName == "System.Object" ||
                 typeName == "System.Enum" || typeName == "System.IEquatable`1" ||
                 typeName == "System.IFormattable");
            bool collectionsForwarder = reference.Name == "System.Collections" &&
                (typeName == "System.Collections.Generic.List`1" ||
                 typeName == "System.Collections.Generic.Dictionary`2");
            if (!exactFixtureFacade || !(runtimeForwarder || collectionsForwarder) ||
                !TryGetFixtureCore(context.Loaded, out _, out string coreVersion))
                return false;
            if (coreVersion == "8.0.0.0")
                return reference.Version == new Version("8.0.0.0");
            return coreVersion == "9.0.0.0" &&
                (reference.Version == new Version("8.0.0.0") ||
                 reference.Version == new Version("9.0.0.0"));
#else
            return false;
#endif
        }

        private static bool TryCheckForwarder(ModuleDefinition facade,
            string typeName, Context context, out string error)
        {
            error = "an external core type has an unknown forwarder";
            ExportedType match = null;
            int count = 0;
            for (int index = 0; index < facade.ExportedTypes.Count; index++)
            {
                ExportedType exported = facade.ExportedTypes[index];
                if (!string.Equals(NormalizeExportedName(exported.FullName), typeName,
                        StringComparison.Ordinal))
                    continue;
                match = exported;
                count++;
            }
            if (count != 1 || match == null ||
                (((uint)match.Attributes & ForwarderFlag) == 0) ||
                !(match.Scope is AssemblyNameReference forwardedAssembly) ||
                !TryGetFixtureCore(context.Loaded, out Assembly coreAssembly,
                    out string coreVersion) ||
                !IsExact(forwardedAssembly, "System.Private.CoreLib", coreVersion,
                    "7cec85d7bea7798e"))
                return false;

            if (!context.TryGetImage(coreAssembly, out Image coreImage) ||
                context.FindType(coreImage.Definition.MainModule, typeName) == null)
                return false;
            error = null;
            return true;
        }

        private static bool TryCheckUnityLeaf(Context context, string typeName,
            string methodName, string[] parameterTypes, out string error)
        {
            ModuleDefinition module = context.Unity.Definition.MainModule;
            TypeDefinition type = context.FindType(module, typeName);
            if (type == null)
            {
                error = "Unity metadata does not directly define " + typeName;
                return false;
            }
            if (!TryCheckTypeDefinitionAncestry(type, context, 0, false,
                    out error))
                return false;
            int count = 0;
            MethodDefinition matched = null;
            for (int index = 0; index < type.Methods.Count; index++)
            {
                MethodDefinition method = type.Methods[index];
                if (method.Name != methodName || method.Parameters.Count != parameterTypes.Length)
                    continue;
                bool match = true;
                for (int parameterIndex = 0; parameterIndex < parameterTypes.Length;
                     parameterIndex++)
                    if (NormalizeTypeName(method.Parameters[parameterIndex].ParameterType) !=
                        parameterTypes[parameterIndex])
                        match = false;
                if (match)
                {
                    matched = method;
                    count++;
                }
            }
            if (count != 1 || matched == null)
            {
                error = "Unity trusted method signature is absent or ambiguous";
                return false;
            }
            return TryCheckMethodSignature(matched, context, out error);
        }

        private static bool HasNoForwarder(ModuleDefinition module,
            HashSet<string> watched)
        {
            for (int index = 0; index < module.ExportedTypes.Count; index++)
                if (watched.Contains(NormalizeExportedName(module.ExportedTypes[index].FullName)))
                    return false;
            return true;
        }

        private static bool IsNativeScope(TypeReference type, Context context)
        {
            if (type is GenericInstanceType generic) type = generic.ElementType;
            return type != null && (ReferenceEquals(type.Scope,
                    context.Native.Definition.MainModule) ||
                type.Scope is AssemblyNameReference assembly &&
                SameIdentity(assembly, context.Native.Definition.Name));
        }

        private static bool IsUnityScope(TypeReference type, Context context)
        {
            if (type is GenericInstanceType generic) type = generic.ElementType;
            return type != null && type.Scope is AssemblyNameReference assembly &&
                SameIdentity(assembly, context.Unity.Definition.Name);
        }

        private static bool IsCoreScope(TypeReference type, Context context)
        {
            if (type is GenericInstanceType generic) type = generic.ElementType;
            return type != null && type.Scope is AssemblyNameReference assembly &&
                IsCoreAssemblyReference(assembly, context);
        }

        private static string NormalizeTypeName(TypeReference type)
        {
            return type == null ? string.Empty : type.FullName.Replace('/', '+');
        }

        private static string NormalizeExportedName(string name)
        {
            return name == null ? string.Empty : name.Replace('/', '+');
        }

        private static bool IsAllowedCoreTypeName(string name)
        {
            for (int index = 0; index < CoreTypeNames.Length; index++)
                if (string.Equals(CoreTypeNames[index], name, StringComparison.Ordinal))
                    return true;
            return false;
        }

        private static string[] GetUnityStructuralTypeNames(Context context)
        {
            return context.Unity.UnityProjection == null
                ? UnityStructuralTypeNames : ProjectedUnityStructuralTypeNames;
        }

        private static bool IsUnityStructuralTypeName(string name, Context context)
        {
            string[] structuralTypes = GetUnityStructuralTypeNames(context);
            for (int index = 0; index < structuralTypes.Length; index++)
                if (string.Equals(structuralTypes[index], name,
                        StringComparison.Ordinal))
                    return true;
            return false;
        }

        internal static bool SameIdentity(AssemblyNameReference left,
            AssemblyNameReference right)
        {
            if (left == null || right == null || left.Name != right.Name ||
                !Equals(left.Version, right.Version) ||
                !string.Equals(left.Culture ?? string.Empty, right.Culture ?? string.Empty,
                    StringComparison.Ordinal) ||
                ((left.Attributes & AssemblyAttributes.Retargetable) != 0) !=
                    ((right.Attributes & AssemblyAttributes.Retargetable) != 0) ||
                ((left.Attributes & AssemblyAttributes.WindowsRuntime) != 0) !=
                    ((right.Attributes & AssemblyAttributes.WindowsRuntime) != 0))
                return false;
            return BytesEqual(left.PublicKeyToken, right.PublicKeyToken);
        }

        private static bool SameIdentity(AssemblyNameReference left, AssemblyName right)
        {
            if (left == null || right == null || left.Name != right.Name ||
                !Equals(left.Version, right.Version) ||
                !string.Equals(left.Culture ?? string.Empty,
                    right.CultureName ?? string.Empty, StringComparison.Ordinal) ||
                ((left.Attributes & AssemblyAttributes.Retargetable) != 0) !=
                    ((right.Flags & AssemblyNameFlags.Retargetable) != 0) ||
                ((left.Attributes & AssemblyAttributes.WindowsRuntime) != 0) !=
                    (right.ContentType == AssemblyContentType.WindowsRuntime))
                return false;
            return BytesEqual(left.PublicKeyToken, right.GetPublicKeyToken());
        }

        private static bool SameIdentity(AssemblyNameDefinition left, AssemblyName right)
        {
            if (left == null || right == null || left.Name != right.Name ||
                !Equals(left.Version, right.Version) ||
                !string.Equals(left.Culture ?? string.Empty,
                    right.CultureName ?? string.Empty, StringComparison.Ordinal) ||
                ((left.Attributes & AssemblyAttributes.Retargetable) != 0) !=
                    ((right.Flags & AssemblyNameFlags.Retargetable) != 0) ||
                ((left.Attributes & AssemblyAttributes.WindowsRuntime) != 0) !=
                    (right.ContentType == AssemblyContentType.WindowsRuntime))
                return false;
            return BytesEqual(left.PublicKeyToken, right.GetPublicKeyToken());
        }

        private static bool IsExact(AssemblyNameReference reference, string name,
            string version, string token)
        {
            return reference != null && reference.Name == name &&
                reference.Version == new Version(version) &&
                string.IsNullOrEmpty(reference.Culture) &&
                (reference.Attributes & AssemblyAttributes.Retargetable) == 0 &&
                (reference.Attributes & AssemblyAttributes.WindowsRuntime) == 0 &&
                string.Equals(ToHex(reference.PublicKeyToken), token,
                    StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsExact(AssemblyName reference, string name,
            string version, string token)
        {
            return reference != null && reference.Name == name &&
                reference.Version == new Version(version) &&
                string.IsNullOrEmpty(reference.CultureName) &&
                reference.ContentType == AssemblyContentType.Default &&
                (reference.Flags & AssemblyNameFlags.Retargetable) == 0 &&
                string.Equals(ToHex(reference.GetPublicKeyToken()), token,
                    StringComparison.OrdinalIgnoreCase);
        }

        private static bool TryMapFixtureFacade(AssemblyNameReference reference,
            Assembly[] loaded, out Assembly assembly)
        {
            assembly = null;
#if NATIVE_CONSTRUCTION_FIXTURE
            bool runtimeFacade = IsExact(reference, "System.Runtime", "8.0.0.0",
                    "b03f5f7f11d50a3a") ||
                IsExact(reference, "System.Runtime", "9.0.0.0",
                    "b03f5f7f11d50a3a");
            bool collectionsFacade = IsExact(reference, "System.Collections", "8.0.0.0",
                    "b03f5f7f11d50a3a") ||
                IsExact(reference, "System.Collections", "9.0.0.0",
                    "b03f5f7f11d50a3a");
            if ((!runtimeFacade && !collectionsFacade) ||
                !TryGetFixtureCore(loaded, out _, out string coreVersion))
            {
                return false;
            }

            bool requestedVersion8 = reference.Version == new Version("8.0.0.0");
            bool requestedVersion9 = reference.Version == new Version("9.0.0.0");
            string targetVersion = coreVersion == "8.0.0.0" && requestedVersion8 ?
                "8.0.0.0" : coreVersion == "9.0.0.0" &&
                (requestedVersion8 || requestedVersion9) ? "9.0.0.0" : null;
            if (targetVersion == null ||
                !TryGetExactLoaded(reference.Name + ", Version=" + targetVersion +
                    ", Culture=neutral, PublicKeyToken=b03f5f7f11d50a3a",
                    loaded, out assembly))
            {
                assembly = null;
                return false;
            }
            return true;
#else
            return false;
#endif
        }

        private static bool TryGetFixtureCore(Assembly[] loaded,
            out Assembly coreAssembly, out string version)
        {
            coreAssembly = null;
            version = null;
            Assembly objectAssembly = typeof(object).Assembly;
            AssemblyName objectIdentity = objectAssembly.GetName();
            if (objectIdentity.Name != "System.Private.CoreLib" ||
                (objectIdentity.Version != new Version("8.0.0.0") &&
                 objectIdentity.Version != new Version("9.0.0.0")) ||
                !string.Equals(ToHex(objectIdentity.GetPublicKeyToken()),
                    "7cec85d7bea7798e", StringComparison.OrdinalIgnoreCase) ||
                !TryGetExactLoaded(objectAssembly.FullName, loaded,
                    out Assembly exactLoaded) || !ReferenceEquals(exactLoaded, objectAssembly))
                return false;
            coreAssembly = objectAssembly;
            version = objectIdentity.Version.ToString();
            return true;
        }

        private static bool TryGetExactLoaded(string fullName, Assembly[] loaded,
            out Assembly assembly)
        {
            assembly = null;
            int count = 0;
            AssemblyName expected;
            try { expected = new AssemblyName(fullName); }
            catch (Exception) { return false; }
            for (int index = 0; index < loaded.Length; index++)
            {
                if (!SameIdentity(loaded[index].GetName(), expected)) continue;
                assembly = loaded[index];
                count++;
            }
            if (count == 1) return true;
            assembly = null;
            return false;
        }

        private static bool SameIdentity(AssemblyName left, AssemblyName right)
        {
            if (left == null || right == null || left.Name != right.Name ||
                !Equals(left.Version, right.Version) ||
                !string.Equals(left.CultureName ?? string.Empty,
                    right.CultureName ?? string.Empty, StringComparison.Ordinal) ||
                left.ContentType != right.ContentType ||
                ((left.Flags & AssemblyNameFlags.Retargetable) != 0) !=
                    ((right.Flags & AssemblyNameFlags.Retargetable) != 0))
                return false;
            return BytesEqual(left.GetPublicKeyToken(), right.GetPublicKeyToken());
        }

        private static bool BytesEqual(byte[] left, byte[] right)
        {
            left = left ?? Array.Empty<byte>();
            right = right ?? Array.Empty<byte>();
            if (left.Length != right.Length) return false;
            for (int index = 0; index < left.Length; index++)
                if (left[index] != right[index]) return false;
            return true;
        }

        private static string ToHex(byte[] bytes)
        {
            if (bytes == null || bytes.Length == 0) return string.Empty;
            var result = new System.Text.StringBuilder(bytes.Length * 2);
            for (int index = 0; index < bytes.Length; index++)
                result.Append(bytes[index].ToString("x2", CultureInfo.InvariantCulture));
            return result.ToString();
        }
    }
}
