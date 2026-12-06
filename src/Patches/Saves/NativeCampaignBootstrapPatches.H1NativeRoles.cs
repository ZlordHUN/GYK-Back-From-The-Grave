using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Persistence;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// Installed-image H1 role discovery. Portable H1 tests select a modeled
    /// native boundary for this leaf while keeping receipt composition, graph
    /// pinning and currentness in the production partial.
    /// </summary>
    internal static partial class NativeCampaignBootstrapPatches
    {
        private static bool TryGetNativeH1ConstructionPatchTargets(
            NativeBootstrapH1ConstructionBackingEvidence backing,
            NativeBootstrapH1SerializerClosureReceipt serializerClosure,
            out MethodBase[] noPatchMethods, out Type[] noInitializerTypes,
            out MethodBase[] serializerGenericDefinitionTargets,
            out MethodBase serializerAdapterTarget,
            out MethodInfo serializerAdapterTranspiler, out string error)
        {
            noPatchMethods = null;
            noInitializerTypes = null;
            serializerGenericDefinitionTargets = null;
            serializerAdapterTarget = null;
            serializerAdapterTranspiler = null;
            error = "the exact H1 backing and serializer closure are unavailable";
            if (backing == null || serializerClosure == null ||
                backing.RawBackingMethods == null ||
                backing.RawBackingMethods.Count != 21 ||
                backing.TrustedEngineMethods == null ||
                backing.TrustedEngineMethods.Count != 2 ||
                backing.TypesWithoutTypeInitializer == null ||
                backing.TypesWithoutTypeInitializer.Count != 13 ||
                serializerClosure.FirstPassMethods == null ||
                serializerClosure.FirstPassMethods.Count != 26 ||
                serializerClosure.UnityMethods == null ||
                serializerClosure.UnityMethods.Count != 12 ||
                !NativeBootstrapH1SerializerClosureAdmission.IsCurrent(
                    serializerClosure, out error))
                return false;

            MethodBase[] raw = backing.RawBackingMethods.ToArray();
            int[] semanticOnlyIndices = { 0, 1, 2, 3, 6 };
            var semanticOnly = new HashSet<int>(semanticOnlyIndices);
            if (raw.Any(method => method == null || method.DeclaringType == null ||
                    !ReferenceEquals(method.DeclaringType.Assembly,
                        typeof(GameSave).Assembly)) ||
                raw.Distinct().Count() != raw.Length ||
                raw[0].DeclaringType != typeof(Item) || !raw[0].IsConstructor ||
                raw[0].GetParameters().Length != 0 ||
                raw[1].DeclaringType != typeof(Item) || !raw[1].IsConstructor ||
                raw[1].GetParameters().Length != 2 ||
                raw[2].Name != "CheckAndInitBagItem" ||
                raw[3].Name != "set_durability" ||
                raw[4].DeclaringType?.Name != "SmartExpression" ||
                !raw[4].IsConstructor ||
                raw[5].DeclaringType != typeof(GameRes) || !raw[5].IsConstructor ||
                raw[6].DeclaringType != typeof(GameRes) ||
                raw[6].Name != "set_durability")
            {
                error = "the immutable H1 construction roles no longer match the exact active/semantic partition";
                return false;
            }

            if (!NativeBootstrapH1PrivateSerializerProbe.TryGetAdapterPatchMethods(
                    serializerClosure, out serializerAdapterTarget,
                    out serializerAdapterTranspiler, out error) ||
                serializerAdapterTarget == null ||
                serializerAdapterTarget.DeclaringType != typeof(SmartSerializer) ||
                !serializerClosure.FirstPassMethods.Contains(serializerAdapterTarget) ||
                serializerAdapterTranspiler == null)
                return false;

            var active = new List<MethodBase>();
            for (int index = 0; index < raw.Length; index++)
                if (!semanticOnly.Contains(index)) active.Add(raw[index]);

            Type refugeeInfo = raw[15].DeclaringType;
            ConstructorInfo refugeeInfoCtor = refugeeInfo?.GetConstructor(
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic |
                    BindingFlags.DeclaredOnly, null, Type.EmptyTypes, null);
            if (refugeeInfoCtor == null) return false;
            active.Add(refugeeInfoCtor);

            MethodBase[] serializerMethodDefinitions = serializerClosure
                .FirstPassMethods.ToArray();
            foreach (MethodBase method in serializerMethodDefinitions)
            {
                if (ReferenceEquals(method, serializerAdapterTarget)) continue;
                if (method.IsGenericMethodDefinition) continue;
                active.Add(method);
            }

            if (!NativeBootstrapH1SerializerClosureAdmission
                    .TryResolveH1ExecutableUses(serializerClosure,
                        out MethodBase[] closedWrappers,
                        out MethodBase[] probeConstructors, out error) ||
                closedWrappers == null || closedWrappers.Length != 11 ||
                probeConstructors == null || probeConstructors.Length != 2)
                return false;
            active.AddRange(closedWrappers);
            active.AddRange(probeConstructors);

            MethodBase[] genericDefinitions = serializerMethodDefinitions
                .Where(method => method is MethodInfo methodInfo &&
                    methodInfo.IsGenericMethodDefinition).ToArray();
            int[] exactGenericDefinitionTokens =
            {
                0x0600014A, 0x0600014B, 0x0600014C,
                0x0600014D, 0x0600014F, 0x06000155
            };
            if (genericDefinitions.Length !=
                    exactGenericDefinitionTokens.Length ||
                exactGenericDefinitionTokens.Any(token =>
                    genericDefinitions.Count(method =>
                        method.MetadataToken == token) != 1))
            {
                error = "the six retained H1 serializer generic definition identities changed";
                return false;
            }
            serializerGenericDefinitionTargets = genericDefinitions;
            active.AddRange(serializerClosure.UnityMethods);

            if (!NativeFreshPersonalStateProducer.TryValidateKernel(
                    typeof(Item).Assembly, typeof(UnityEngine.Object).Assembly,
                    out NativeFreshPersonalStateProducer.FreshKernelAdmission kernel,
                    out error)) return false;
            try
            {
                active.AddRange(kernel.ActiveMethods);
                active.AddRange(kernel.TrustedEngineMethods);
                if (!kernel.ValidateContentBoundary(out error)) return false;
            }
            finally { kernel.Dispose(); }

            if (active.Any(method => method == null ||
                    method.ContainsGenericParameters || method.GetMethodBody() == null) ||
                backing.PresentNativeTypeInitializers == null ||
                backing.PresentNativeTypeInitializers.Count != 2)
            {
                error = "the exact H1 active executed method graph is incomplete or duplicated";
                return false;
            }

            MethodBase exactSerializerAdapterTarget = serializerAdapterTarget;
            active.RemoveAll(method => ReferenceEquals(method,
                exactSerializerAdapterTarget));
            noPatchMethods = active.Distinct().ToArray();
            noInitializerTypes = backing.TypesWithoutTypeInitializer.ToArray();
            error = string.Empty;
            return true;
        }

        private static bool TryGetNativeH1AdaptedExecutionTargets(
            MethodBase serializerAdapterTarget,
            out MethodBase gameSaveConstructor,
            out MethodBase inventoryInitialization,
            out MethodBase itemDefaultConstructor,
            out MethodBase itemStringConstructor,
            out MethodBase inventorySize,
            out MethodBase setParam,
            out MethodBase setResource,
            out MethodBase setHealth, out string error)
        {
            gameSaveConstructor = null;
            inventoryInitialization = null;
            itemDefaultConstructor = null;
            itemStringConstructor = null;
            inventorySize = null;
            setParam = null;
            setResource = null;
            setHealth = null;
            error = "the exact H1 adapted native execution targets are unavailable";
            if (serializerAdapterTarget == null ||
                !NativeCampaignBootstrapIngress.TryResolveNativePayloadH1Shapes(
                    out NativeCampaignBootstrapIngress.NativePayloadShapes shapes,
                    out error))
                return false;

            const BindingFlags instanceMembers = BindingFlags.Instance |
                BindingFlags.Public | BindingFlags.NonPublic;
            gameSaveConstructor = typeof(GameSave).GetConstructor(instanceMembers,
                null, Type.EmptyTypes, null);
            inventoryInitialization = shapes?.Bootstrap?.InitPlayersInventory;
            itemDefaultConstructor = typeof(Item).GetConstructor(instanceMembers,
                null, Type.EmptyTypes, null);
            itemStringConstructor = typeof(Item).GetConstructor(instanceMembers,
                null, new[] { typeof(string) }, null);
            inventorySize = typeof(Item).GetMethod("SetInventorySize",
                instanceMembers, null, new[] { typeof(int) }, null);
            setParam = typeof(Item).GetMethod("SetParam", instanceMembers,
                null, new[] { typeof(string), typeof(float) }, null);
            setResource = typeof(GameRes).GetMethod("Set", instanceMembers,
                null, new[] { typeof(string), typeof(float) }, null);
            setHealth = typeof(Item).GetProperty("hp", instanceMembers)?
                .GetSetMethod(true);

            MethodBase[] targets =
            {
                gameSaveConstructor, inventoryInitialization,
                itemDefaultConstructor, itemStringConstructor, inventorySize,
                setParam, setResource, setHealth, serializerAdapterTarget
            };
            if (targets.Any(target => target == null) ||
                targets.Distinct().Count() != targets.Length ||
                gameSaveConstructor.DeclaringType != typeof(GameSave) ||
                itemDefaultConstructor.DeclaringType != typeof(Item) ||
                itemStringConstructor.DeclaringType != typeof(Item) ||
                inventorySize.DeclaringType != typeof(Item) ||
                setParam.DeclaringType != typeof(Item) ||
                setResource.DeclaringType != typeof(GameRes) ||
                setHealth.DeclaringType != typeof(Item))
            {
                error = "the exact H1 adapted constructor and inventory callsite identities are incomplete or duplicated";
                return false;
            }

            error = string.Empty;
            return true;
        }

    }
}
