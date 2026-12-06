using System.Threading;
using GraveyardKeeperCoop.Network;
using GraveyardKeeperCoop.Multiplayer.Persistence;

namespace GraveyardKeeperCoop.Multiplayer
{
    internal static partial class LocalHostNativeReadCoordinator
    {
        /// <summary>
        /// Makes the exact received materialization sticky on the native
        /// typed-checkpoint route. This records only the exact decoded object;
        /// it does not create a LocalHost source or custody surrogate.
        /// </summary>
        internal static bool MarkReceivedTypedCheckpointRequired(
            SaveTransferManager.ReceivedTypedEntryMaterialization exactMaterialization)
        {
            GameSave exactSave = exactMaterialization?.DecodedSave;
            if (exactSave == null ||
                !SaveTransferManager.IsReceivedTypedMaterializationPublished(
                    exactMaterialization) ||
                !exactMaterialization.IsPassiveCurrent())
                return false;

            lock (Sync)
            {
                if (!exactMaterialization.IsPassiveCurrent()) return false;
                typedCheckpointRequiredRouteSave = exactSave;
            }

            return exactMaterialization.IsPassiveCurrent() &&
                ReferenceEquals(typedCheckpointRequiredRouteSave, exactSave);
        }
        /// <summary>
        /// Takes a callback-free snapshot of the exact active typed checkpoint
        /// custody at native StartPlayingGame entry. This is not a content
        /// admission API: it returns only the retained source objects and roots.
        /// </summary>
        internal static bool TryCaptureActiveTypedStartupCustody(
            GameSave exactSave, out TypedCheckpointCustody head,
            out object activeWorldCustody, out WorldGenerationNativeRoots roots)
        {
            head = null;
            activeWorldCustody = null;
            roots = null;
            if (exactSave == null) return false;

            // The received path is a separate closed source variant. Preserve
            // its actual retention handle and never synthesize a LocalHost
            // PostDecodeSource or ActiveTypedWorldCustody around it.
            if (SaveTransferManager.TryGetPromotedReceivedTypedCheckpoint(
                    exactSave, out head, out activeWorldCustody, out roots))
                return true;
            ActiveTypedWorldCustody active;
            PostDecodeSource source;
            lock (Sync)
            {
                active = ActiveTypedWorld;
                source = active?.Source;
                if (active == null || source == null || active.Head == null ||
                    active.Roots == null || !ReferenceEquals(ActiveTypedWorld, active) ||
                    !ReferenceEquals(activePostDecodeSource, source) ||
                    !ReferenceEquals(source.ActiveTypedWorldCustody, active) ||
                    !ReferenceEquals(source.TypedCheckpoint, active.Head) ||
                    !ReferenceEquals(active.Decoded, exactSave) ||
                    !ReferenceEquals(active.Head.DecodedSave, exactSave) ||
                    !ReferenceEquals(source.Game, MainGame.me) ||
                    !ReferenceEquals(source.Game?.save, exactSave) ||
                    !ReferenceEquals(source.Game?.save_slot, source.Slot) ||
                    !ReferenceEquals(source.Slot?.linked_save, exactSave))
                    return false;
                head = active.Head;
                activeWorldCustody = active;
                roots = active.Roots;
            }

            // These checks read only the exact retained root identities and
            // source-lifetime bit. They do not reopen the selected head.
            if (!head.IsSourceLifetimeCurrent() || !roots.IsCurrent() ||
                !ReferenceEquals(ActiveTypedWorld, active) ||
                !ReferenceEquals(activePostDecodeSource, source) ||
                !ReferenceEquals(activeWorldCustody, active))
            {
                head = null;
                activeWorldCustody = null;
                roots = null;
                return false;
            }
            return true;
        }

        /// <summary>
        /// Callback-free recheck for a startup claim that already pinned this
        /// exact active custody, selected head and generation roots.
        /// </summary>
        internal static bool IsCapturedTypedStartupCustodyCurrent(
            object activeWorldCustody, GameSave exactSave,
            TypedCheckpointCustody exactHead, WorldGenerationNativeRoots exactRoots)
        {
            if (SaveTransferManager.IsPromotedReceivedTypedWorldCurrent(
                    activeWorldCustody, exactSave, exactHead, exactRoots))
                return true;

            if (!(activeWorldCustody is ActiveTypedWorldCustody active) ||
                exactSave == null || exactHead == null || exactRoots == null ||
                !ReferenceEquals(active.Head, exactHead) ||
                !ReferenceEquals(active.Roots, exactRoots) ||
                !ReferenceEquals(active.Decoded, exactSave))
                return false;
            return active.IsCurrent(exactSave, exactHead) &&
                ReferenceEquals(active.Roots, exactRoots) &&
                exactRoots.IsCurrent() &&
                Volatile.Read(ref active.Source.TypedCheckpointRequired) != 0;
        }

        /// <summary>
        /// Final callback-free identity fence before a host startup preparation
        /// publishes manager fields. Unlike a custody admission query, this
        /// compares only the already captured active-world owner references and
        /// its required-route bit; callers must separately validate source
        /// lifetime and native roots before using the snapshot.
        /// </summary>
        internal static bool IsActiveTypedStartupCustodyIdentityCurrent(
            object activeWorldCustody, GameSave exactSave,
            TypedCheckpointCustody exactHead, WorldGenerationNativeRoots exactRoots)
        {
            if (!(activeWorldCustody is ActiveTypedWorldCustody active) ||
                exactSave == null || exactHead == null || exactRoots == null)
                return false;

            PostDecodeSource source = active.Source;
            return source != null &&
                ReferenceEquals(ActiveTypedWorld, active) &&
                ReferenceEquals(activePostDecodeSource, source) &&
                ReferenceEquals(source.ActiveTypedWorldCustody, active) &&
                ReferenceEquals(source.TypedCheckpoint, exactHead) &&
                ReferenceEquals(active.Head, exactHead) &&
                ReferenceEquals(active.Decoded, exactSave) &&
                ReferenceEquals(exactHead.DecodedSave, exactSave) &&
                ReferenceEquals(active.Roots, exactRoots) &&
                ReferenceEquals(source.Game, MainGame.me) &&
                ReferenceEquals(source.Game?.save, exactSave) &&
                ReferenceEquals(source.Game?.save_slot, source.Slot) &&
                ReferenceEquals(source.Slot?.linked_save, exactSave) &&
                Volatile.Read(ref source.TypedCheckpointRequired) != 0;
        }
    }
}
