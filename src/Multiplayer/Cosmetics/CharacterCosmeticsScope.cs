using System;
using GraveyardKeeperCoop.Multiplayer.Characters;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Committed appearance and edit-token lifetime, independent of rendering,
    /// config and transport. The adapter supplies current admission validation;
    /// a continuation alone is not authority to mutate a character.
    /// </summary>
    internal sealed class CharacterCosmeticsScope
    {
        private ulong generation = 1;
        private bool exhausted;
        private bool blocked;
        private CharacterHandleContinuation continuation;
        private CharacterCosmeticsState state;

        public bool HasScope => continuation != null;
        public bool IsBlocked => blocked || exhausted;
        public CharacterHandleContinuation Continuation => continuation;
        internal ulong Generation => generation;

        public bool TryInstall(
            CharacterHandleContinuation candidateContinuation,
            CharacterCosmeticsState candidate)
        {
            if (!CharacterCosmeticsState.EnsureCoverage() || candidateContinuation == null || candidate == null || exhausted)
                return false;
            if (!AdvanceGeneration())
                return false;
            continuation = candidateContinuation;
            state = candidate;
            blocked = false;
            return true;
        }

        public bool TryGetState(
            Func<CharacterHandleContinuation, bool> validate,
            out CharacterCosmeticsState captured)
        {
            captured = null;
            if (!CharacterCosmeticsState.EnsureCoverage() || !HasScope || !ValidateScope(validate) ||
                !CharacterCosmeticsState.EnsureCoverage())
                return false;
            captured = state;
            return captured != null;
        }

        public bool TryBeginEdit(
            Func<CharacterHandleContinuation, bool> validate, out ulong token)
        {
            token = 0;
            if (!CharacterCosmeticsState.EnsureCoverage() || !ValidateScope(validate) ||
                !CharacterCosmeticsState.EnsureCoverage() || !AdvanceGeneration())
                return false;
            token = generation;
            return true;
        }

        public bool IsCurrentEdit(
            ulong token, Func<CharacterHandleContinuation, bool> validate)
        {
            return CharacterCosmeticsState.EnsureCoverage() && token != 0 && token == generation && ValidateScope(validate) &&
                token == generation && CharacterCosmeticsState.EnsureCoverage();
        }

        public bool TryCommit(
            ulong token, CharacterCosmeticsState candidate,
            Func<CharacterHandleContinuation, bool> validate)
        {
            if (!CharacterCosmeticsState.EnsureCoverage() || candidate == null || !IsCurrentEdit(token, validate))
                return false;
            if (HasScope)
                state = candidate;
            // In default mode the adapter owns machine-config persistence.
            return true;
        }

        public void Invalidate()
        {
            AdvanceGeneration();
            continuation = null;
            state = null;
            blocked = true;
        }

        public bool UseLocalDefault()
        {
            if (!AdvanceGeneration())
                return false;
            continuation = null;
            state = null;
            blocked = false;
            return true;
        }

        private bool ValidateScope(Func<CharacterHandleContinuation, bool> validate)
        {
            if (IsBlocked)
                return false;
            if (!HasScope)
                return true;

            ulong capturedGeneration = generation;
            CharacterHandleContinuation capturedContinuation = continuation;
            bool valid = false;
            try
            {
                valid = validate != null && validate(capturedContinuation);
            }
            catch (Exception)
            {
                valid = false;
            }

            // A callback cannot authorize, or invalidate, a replacement scope.
            if (generation != capturedGeneration ||
                !object.ReferenceEquals(continuation, capturedContinuation))
                return false;
            if (!valid)
            {
                Invalidate();
                return false;
            }
            return true;
        }

        private bool AdvanceGeneration()
        {
            if (exhausted || generation == ulong.MaxValue)
            {
                exhausted = true;
                blocked = true;
                continuation = null;
                state = null;
                return false;
            }
            generation++;
            return true;
        }
    }
}
