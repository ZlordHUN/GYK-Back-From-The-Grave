using System.Runtime.CompilerServices;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>Tracks one terminal native-bootstrap owner until its exact load
    /// cycle is reset. This small registry lets the world-entry reset path retire
    /// an old latch without adopting a replacement cycle.
    /// </summary>
    internal static class NativeBootstrapFailureLease
    {
        private sealed class Binding
        {
            internal object Owner;
            internal object Cycle;
            internal WorldEntryLoadAttempt Attempt;
            internal ulong Generation;
        }

        private static readonly ConditionalWeakTable<GameLoadSync, Binding> Bindings =
            new ConditionalWeakTable<GameLoadSync, Binding>();
        private static readonly object Gate = new object();

        internal static bool HasBinding(GameLoadSync sync)
        {
            if (sync == null) return false;
            lock (Gate) return Bindings.TryGetValue(sync, out _);
        }

        internal static bool TryBind(GameLoadSync sync, object owner, object cycle,
            WorldEntryLoadAttempt attempt, ulong generation)
        {
            if (sync == null || owner == null || cycle == null || attempt == null ||
                generation == 0 || attempt.WorldGenerationId != generation)
                return false;
            lock (Gate)
            {
                if (Bindings.TryGetValue(sync, out _)) return false;
                Bindings.Add(sync, new Binding
                {
                    Owner = owner, Cycle = cycle, Attempt = attempt,
                    Generation = generation
                });
                return true;
            }
        }

        internal static bool IsExact(GameLoadSync sync, object owner, object cycle,
            WorldEntryLoadAttempt attempt, ulong generation)
        {
            if (sync == null || owner == null || cycle == null || attempt == null ||
                generation == 0) return false;
            lock (Gate)
            {
                return Bindings.TryGetValue(sync, out Binding binding) &&
                    ReferenceEquals(binding.Owner, owner) &&
                    ReferenceEquals(binding.Cycle, cycle) &&
                    ReferenceEquals(binding.Attempt, attempt) &&
                    binding.Generation == generation &&
                    attempt.WorldGenerationId == generation;
            }
        }

        internal static void RetireForCycle(GameLoadSync sync, object cycle,
            WorldEntryLoadAttempt attempt)
        {
            if (sync == null || cycle == null || attempt == null) return;
            lock (Gate)
            {
                if (Bindings.TryGetValue(sync, out Binding binding) &&
                    ReferenceEquals(binding.Cycle, cycle) &&
                    ReferenceEquals(binding.Attempt, attempt) &&
                    binding.Generation == attempt.WorldGenerationId)
                    Bindings.Remove(sync);
            }
        }

        internal static void ClearExact(GameLoadSync sync, object owner, object cycle,
            WorldEntryLoadAttempt attempt, ulong generation)
        {
            if (!IsExact(sync, owner, cycle, attempt, generation)) return;
            lock (Gate)
            {
                if (Bindings.TryGetValue(sync, out Binding binding) &&
                    ReferenceEquals(binding.Owner, owner) &&
                    ReferenceEquals(binding.Cycle, cycle) &&
                    ReferenceEquals(binding.Attempt, attempt) &&
                    binding.Generation == generation)
                    Bindings.Remove(sync);
            }
        }
    }
}
