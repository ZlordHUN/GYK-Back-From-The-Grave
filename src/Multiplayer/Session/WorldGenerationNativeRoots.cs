using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Exact roots of one locally installed native world. An attempt descriptor
    /// cannot produce this proof; it is captured only after MainGame, save,
    /// selected slot, and world root all exist together.
    /// </summary>
    internal sealed class WorldGenerationNativeRoots : IWorldGenerationNativeRootProof
    {
        private readonly MainGame game;
        private readonly GameSave save;
        private readonly SaveSlotData slot;
        private readonly object worldRoot;

        private WorldGenerationNativeRoots(MainGame game, GameSave save,
            SaveSlotData slot, object worldRoot)
        {
            this.game = game;
            this.save = save;
            this.slot = slot;
            this.worldRoot = worldRoot;
        }

        internal static bool TryCapture(out WorldGenerationNativeRoots roots)
            => TryCapture(MainGame.me, MainGame.me?.save,
                MainGame.me?.save_slot, out roots);

        internal static bool TryCapture(MainGame expectedGame,
            GameSave expectedSave, SaveSlotData expectedSlot,
            out WorldGenerationNativeRoots roots)
        {
            roots = null;
            MainGame game = MainGame.me;
            GameSave save = game?.save;
            SaveSlotData slot = game?.save_slot;
            object worldRoot = game?.world_root;
            if (!ReferenceEquals(game, expectedGame) ||
                !ReferenceEquals(save, expectedSave) ||
                !ReferenceEquals(slot, expectedSlot) || game == null ||
                game.world_root == null ||
                save == null || slot == null || worldRoot == null)
                return false;

            var candidate = new WorldGenerationNativeRoots(game, save, slot, worldRoot);
            if (!candidate.IsCurrent()) return false;
            roots = candidate;
            return true;
        }

        public bool IsCurrent() => game != null && save != null && slot != null &&
            worldRoot != null && game.world_root != null &&
            ReferenceEquals(MainGame.me, game) &&
            ReferenceEquals(game.save, save) && ReferenceEquals(game.save_slot, slot) &&
            ReferenceEquals(slot.linked_save, save) &&
            ReferenceEquals(game.world_root, worldRoot);

        /// <summary>
        /// Diagnostics only: which of <see cref="IsCurrent"/>'s pins no longer
        /// holds, or null while all hold.
        /// </summary>
        internal string DescribeStaleness() =>
            game == null || save == null || slot == null || worldRoot == null ? "the world roots are incomplete" :
            !ReferenceEquals(MainGame.me, game) ? "the game object was replaced" :
            game.world_root == null ? "the world root is gone" :
            !ReferenceEquals(game.save, save) ? "the game's save object was replaced" :
            !ReferenceEquals(game.save_slot, slot)
                ? "the game's save slot was replaced (now '" + game.save_slot?.filename_no_extension +
                  "', joined as '" + slot.filename_no_extension + "')" :
            !ReferenceEquals(slot.linked_save, save) ? "the save slot's linked save was replaced" :
            !ReferenceEquals(game.world_root, worldRoot) ? "the world root was replaced" : null;

        public bool SameNativeRoots(IWorldGenerationNativeRootProof other) =>
            other is WorldGenerationNativeRoots roots &&
            ReferenceEquals(game, roots.game) && ReferenceEquals(save, roots.save) &&
            ReferenceEquals(slot, roots.slot) && ReferenceEquals(worldRoot, roots.worldRoot);
    }
}
