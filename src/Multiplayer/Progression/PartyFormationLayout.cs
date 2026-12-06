using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Which staged party arrangement is being laid out. Zero is the refused value so
    /// a default-initialised or unknown kind can never select a layout by accident.
    /// </summary>
    public enum PartyFormationKind : byte
    {
        None = 0,

        /// <summary>
        /// The party faces a story actor (the Red Eye prologue encounter): a front pair
        /// across the encounter axis, later members in a row behind it.
        /// </summary>
        Encounter = 1,

        /// <summary>
        /// The party stands on the house carpet after the prologue respawn: the
        /// original pair, later members toward the open end of the carpet.
        /// </summary>
        HouseCarpet = 2
    }

    /// <summary>
    /// Why a formation was refused. Every refusal names one cause so a caller can log
    /// it; a peer that is refused keeps its previous presentation instead of placing
    /// anybody at a guessed position. Values are pinned: appended, never renumbered.
    /// </summary>
    public enum PartyFormationFault : byte
    {
        None = 0,

        /// <summary>No roster, or a roster without members.</summary>
        EmptyRoster = 1,

        /// <summary>A member id of zero, which is no Steam account.</summary>
        InvalidMember = 2,

        /// <summary>The same account twice: two slots for one player.</summary>
        DuplicateMember = 3,

        /// <summary>
        /// More members than <see cref="PartyFormationLayout.MaxPartySize"/>, or a
        /// slot buffer too small for the roster.
        /// </summary>
        CapacityExceeded = 4,

        /// <summary>
        /// A spacing that is not a positive finite number, a direction that is not
        /// finite, or an offset that would not be finite.
        /// </summary>
        InvalidGeometry = 5,

        /// <summary>A kind that is zero or not declared.</summary>
        UnknownKind = 6,

        /// <summary>
        /// A roster that is not in ascending Steam ID order. Slots are positions in
        /// that order; accepting any other order would let two peers that enumerate
        /// the lobby differently give one player two different slots.
        /// </summary>
        UnorderedRoster = 7,

        /// <summary>
        /// The kind defines no arrangement for this many players (the house carpet is
        /// only rearranged for three and four; one and two keep the native respawn).
        /// </summary>
        UnsupportedPartySize = 8
    }

    /// <summary>
    /// One member's place in a formation: an offset from the formation anchor, not a
    /// world position. The anchor and the conversion to a scene position stay with
    /// the caller, which keeps this value free of engine types and identical on every
    /// peer that was given the same roster, direction and spacing.
    /// </summary>
    public readonly struct PartyFormationSlot
    {
        public PartyFormationSlot(ulong steamId, int index, int row, float offsetX, float offsetY)
        {
            SteamId = steamId;
            Index = index;
            Row = row;
            OffsetX = offsetX;
            OffsetY = offsetY;
        }

        /// <summary>The member standing here; zero only in an unassigned slot.</summary>
        public ulong SteamId { get; }

        /// <summary>Position of the member in the ascending roster.</summary>
        public int Index { get; }

        /// <summary>
        /// Zero for the original pair. For an encounter, one is the rear row; on the
        /// carpet, each later member is one further row toward the open end.
        /// </summary>
        public int Row { get; }

        public float OffsetX { get; }

        public float OffsetY { get; }

        /// <summary>False for the default value a refused build leaves behind.</summary>
        public bool IsAssigned
        {
            get { return SteamId != 0UL; }
        }
    }

    /// <summary>
    /// Where each member of a two-, three- or four-player party stands in a staged
    /// scene, as a function of the ordered roster alone.
    ///
    /// The prologue formation was computed inside the session manager from the Steam
    /// lobby list and engine vectors, where it cannot be executed without the game.
    /// This class restates the same slot order and the same arithmetic without any
    /// engine, Steam or local-player input, so that every peer derives the same slot
    /// for the same Steam ID and so that the geometry can be tested. The layout
    /// deliberately has no notion of "me": a layout that depended on the local player
    /// would differ between the machines that have to agree on it. The one call that
    /// takes the local player, <see cref="TryOrderLoadedRoster"/>, uses it only to keep
    /// that player in the party; the same loaded set gives every peer the same party.
    ///
    /// The session manager lays out the Red Eye encounter and the house carpet
    /// through this class and holds no copy of the offsets. Its roster is the
    /// loaded players only (<see cref="TryOrderLoadedRoster"/>).
    /// </summary>
    public static class PartyFormationLayout
    {
        /// <summary>The largest party a session admits, and the capacity of every buffer here.</summary>
        public const int MaxPartySize = 4;

        /// <summary>The house carpet is rearranged only from this party size upward.</summary>
        public const int MinCarpetPartySize = 3;

        /// <summary>
        /// The rear row stands this much further apart than the columns, so the
        /// members behind the front pair are not hidden by it.
        /// </summary>
        public const float RearRowSpacingMultiplier = 1.15f;

        /// <summary>
        /// A direction whose squared length is not above this is treated as "no
        /// direction": the actor stands on the anchor, and normalising it would turn
        /// positional noise into an arbitrary facing.
        /// </summary>
        public const float DegenerateTowardSquaredLength = 0.01f;

        /// <summary>
        /// Puts the members of a party into the one order every peer uses: ascending
        /// Steam ID. The order must not depend on who is host or on the order in
        /// which a peer happens to enumerate the lobby, because the slot is the
        /// position in this order.
        ///
        /// Refuses a missing or empty list, a zero id, a repeated id and a fifth
        /// member. Members are examined in enumeration order and the first offending
        /// one decides the fault; enumeration stops there, so an oversized input is
        /// never read past its fifth element. A refusal returns an empty array.
        /// </summary>
        public static bool TryOrderRoster(
            IEnumerable<ulong> members,
            out ulong[] ordered,
            out PartyFormationFault fault)
        {
            ordered = new ulong[0];
            if (members == null)
            {
                fault = PartyFormationFault.EmptyRoster;
                return false;
            }

            ulong[] held = new ulong[MaxPartySize];
            int count = 0;
            foreach (ulong member in members)
            {
                if (count == MaxPartySize)
                {
                    fault = PartyFormationFault.CapacityExceeded;
                    return false;
                }

                if (member == 0UL)
                {
                    fault = PartyFormationFault.InvalidMember;
                    return false;
                }

                for (int i = 0; i < count; i++)
                {
                    if (held[i] == member)
                    {
                        fault = PartyFormationFault.DuplicateMember;
                        return false;
                    }
                }

                int at = count;
                while (at > 0 && held[at - 1] > member)
                {
                    held[at] = held[at - 1];
                    at--;
                }

                held[at] = member;
                count++;
            }

            if (count == 0)
            {
                fault = PartyFormationFault.EmptyRoster;
                return false;
            }

            ordered = new ulong[count];
            Array.Copy(held, ordered, count);
            fault = PartyFormationFault.None;
            return true;
        }

        /// <summary>
        /// The party that stands in a staged scene: the local player and every other
        /// lobby member that has loaded into this world, in the one order every peer
        /// uses (ascending Steam ID, the order of <see cref="TryOrderRoster"/>).
        ///
        /// The local player is in whatever the predicate says about it (it is never put
        /// to the predicate), with one exception: when more than
        /// <see cref="MaxPartySize"/> members qualify, the first four in ascending
        /// order are kept, and the local player is cut if it is not among them. A
        /// session admits at most four, so that clamp does not arise in play.
        ///
        /// Another member is in only when <paramref name="isLoaded"/> answers true for
        /// it. A lobby member that has not loaded gets no slot, so it moves nobody and
        /// leaves the places of the others where they were; it takes a slot on the
        /// call after it has loaded. A member that left the lobby is gone from the next
        /// call, so the line closes up (nobody holds a place for a leaver). A missing
        /// predicate leaves the local player alone: nobody else is proven loaded. A
        /// zero id is no account and is skipped, and an id seen twice counts once.
        ///
        /// <paramref name="ordered"/> is cleared first and filled with the result, so
        /// a refusal leaves it empty. Returns false, with nothing placed, when the
        /// output list is missing or the local player is zero (no account to anchor
        /// the party on). The predicate runs once per other member and must not change
        /// the lobby; a predicate that throws fails the whole call closed, with an
        /// empty list, rather than guessing who has loaded.
        /// </summary>
        public static bool TryOrderLoadedRoster(
            IEnumerable<ulong> lobbyMembers,
            Func<ulong, bool> isLoaded,
            ulong local,
            List<ulong> ordered)
        {
            if (ordered == null)
                return false;

            ordered.Clear();
            if (local == 0UL)
                return false;

            var qualified = new List<ulong>(MaxPartySize + 1) { local };
            try
            {
                if (isLoaded != null && lobbyMembers != null)
                {
                    foreach (ulong member in lobbyMembers)
                    {
                        if (member == 0UL || member == local || qualified.Contains(member))
                            continue;

                        if (isLoaded(member))
                            qualified.Add(member);
                    }
                }
            }
            catch (Exception)
            {
                ordered.Clear();
                return false;
            }

            qualified.Sort();
            int keep = qualified.Count < MaxPartySize ? qualified.Count : MaxPartySize;
            for (int i = 0; i < keep; i++)
                ordered.Add(qualified[i]);
            return true;
        }

        /// <summary>
        /// The slot of a member in an ordered roster, or -1 when the roster is
        /// missing, larger than a party, or does not contain the id. Zero is never
        /// found. The roster is trusted to come from <see cref="TryOrderRoster"/>;
        /// <see cref="TryBuild"/> is the call that verifies the order.
        /// </summary>
        public static int IndexOf(IReadOnlyList<ulong> orderedRoster, ulong steamId)
        {
            if (orderedRoster == null || steamId == 0UL)
                return -1;

            int count = orderedRoster.Count;
            if (count > MaxPartySize)
                return -1;

            for (int i = 0; i < count; i++)
            {
                if (orderedRoster[i] == steamId)
                    return i;
            }

            return -1;
        }

        /// <summary>
        /// Turns the vector from the formation anchor to the actor the party faces
        /// into a unit direction. The raw vector is the input on purpose: the
        /// threshold below which there is no usable direction is part of the layout,
        /// and every peer must apply the same one. A degenerate vector falls back to
        /// facing right (1, 0) rather than being refused, because the party still has
        /// to stand somewhere when the actor is on the anchor or not resolved.
        ///
        /// A vector with a component that is not finite, or so long that its squared
        /// length is not finite, is refused and leaves (0, 0).
        /// </summary>
        public static bool TryNormalizeToward(
            float towardX,
            float towardY,
            out float unitX,
            out float unitY)
        {
            unitX = 0f;
            unitY = 0f;
            if (!IsFinite(towardX) || !IsFinite(towardY))
                return false;

            float squared = towardX * towardX + towardY * towardY;
            if (!IsFinite(squared))
                return false;

            if (squared > DegenerateTowardSquaredLength)
            {
                float length = (float)Math.Sqrt(squared);
                unitX = towardX / length;
                unitY = towardY / length;
                return true;
            }

            unitX = 1f;
            unitY = 0f;
            return true;
        }

        /// <summary>
        /// The offset of one slot of an encounter formation from its anchor.
        ///
        /// Members stand beside one another across the encounter axis; further rows
        /// extend away from the actor, so the front pair stays centred on the anchor
        /// a single player would have used. The lateral axis is the direction turned
        /// a quarter turn: (-y, x). One player stands on the anchor; two form the
        /// pair; the third stands alone on the axis behind it; with four, the rear
        /// pair stands directly behind the front pair.
        ///
        /// Each intermediate is rounded to single precision where the engine vector
        /// arithmetic this restates stored it in a vector component, so that a later
        /// replacement of that arithmetic by this method moves nobody.
        ///
        /// Refuses a party size outside 1..4, a slot outside the party, a spacing
        /// that is not a positive finite number, a direction that is not finite and
        /// an offset that would not be finite. A refusal leaves (0, 0); a caller must
        /// read the return value, since (0, 0) is also the valid single-player slot.
        /// </summary>
        public static bool TryGetEncounterOffset(
            int slot,
            int partySize,
            float towardX,
            float towardY,
            float columnSpacing,
            out float dx,
            out float dy)
        {
            dx = 0f;
            dy = 0f;
            if (partySize < 1 || partySize > MaxPartySize || slot < 0 || slot >= partySize)
                return false;
            if (!IsUsableSpacing(columnSpacing))
                return false;

            float unitX;
            float unitY;
            if (!TryNormalizeToward(towardX, towardY, out unitX, out unitY))
                return false;

            float lateralX = -unitY;
            float lateralY = unitX;
            float rowSpacing = columnSpacing * RearRowSpacingMultiplier;

            float x;
            float y;
            if (partySize == 1)
            {
                x = 0f;
                y = 0f;
            }
            else if (partySize == 2 || (partySize == 3 && slot < 2))
            {
                float side = (slot == 0 ? -0.5f : 0.5f) * columnSpacing;
                x = lateralX * side;
                y = lateralY * side;
            }
            else if (partySize == 3)
            {
                x = (-unitX) * rowSpacing;
                y = (-unitY) * rowSpacing;
            }
            else
            {
                float side = (slot % 2 == 0 ? -0.5f : 0.5f) * columnSpacing;
                float pairX = lateralX * side;
                float pairY = lateralY * side;
                if (slot < 2)
                {
                    x = pairX;
                    y = pairY;
                }
                else
                {
                    x = pairX - (float)(unitX * rowSpacing);
                    y = pairY - (float)(unitY * rowSpacing);
                }
            }

            if (!IsFinite(x) || !IsFinite(y))
                return false;

            dx = x;
            dy = y;
            return true;
        }

        /// <summary>
        /// The offset of one slot of the house-carpet arrangement from the native
        /// respawn point, which is centred on the carpet. The original pair keeps its
        /// lower and upper places; later members extend downward, toward the chest at
        /// the open end of the carpet, one spacing apart.
        ///
        /// Defined only for three and four players: with one or two the native
        /// respawn already places everybody, and moving them would change a scene
        /// that works. Refuses every other party size, a slot outside the party, a
        /// spacing that is not a positive finite number and an offset that would not
        /// be finite. A refusal leaves (0, 0).
        /// </summary>
        public static bool TryGetCarpetOffset(
            int slot,
            int partySize,
            float spacing,
            out float dx,
            out float dy)
        {
            dx = 0f;
            dy = 0f;
            if (partySize < MinCarpetPartySize || partySize > MaxPartySize || slot < 0 || slot >= partySize)
                return false;
            if (!IsUsableSpacing(spacing))
                return false;

            float y;
            switch (slot)
            {
                case 0:
                    y = -(spacing * 0.5f);
                    break;
                case 1:
                    y = spacing * 0.5f;
                    break;
                default:
                    y = -(spacing * (slot - 0.5f));
                    break;
            }

            if (!IsFinite(y))
                return false;

            dy = y;
            return true;
        }

        /// <summary>
        /// Lays out a whole party: one slot per member of the ordered roster, written
        /// to the first <paramref name="count"/> entries of the caller's buffer.
        ///
        /// Everything is validated before a slot is written, in this order: the kind,
        /// the roster (present, at most four, no zero id, no repeat, ascending), the
        /// party size the kind supports, the geometry, the buffer. The direction is
        /// read only for an encounter; the carpet has a fixed axis. The roster is
        /// re-verified here rather than trusted, because the slot of a member is its
        /// position in it and a roster a caller assembled in lobby order would give
        /// different peers different slots.
        ///
        /// The buffer is cleared on every call, so a refusal leaves a count of zero
        /// and only default slots, and a smaller party never leaves the slot of a
        /// departed member behind. The buffer is caller-owned so that a per-frame
        /// caller allocates nothing.
        /// </summary>
        public static bool TryBuild(
            PartyFormationKind kind,
            IReadOnlyList<ulong> orderedRoster,
            float towardX,
            float towardY,
            float columnSpacing,
            PartyFormationSlot[] buffer,
            out int count,
            out PartyFormationFault fault)
        {
            count = 0;
            if (buffer != null)
                Array.Clear(buffer, 0, buffer.Length);

            int size;
            fault = Validate(kind, orderedRoster, towardX, towardY, columnSpacing, buffer, out size);
            if (fault != PartyFormationFault.None)
                return false;

            for (int slot = 0; slot < size; slot++)
            {
                float dx;
                float dy;
                int row;
                bool placed;
                if (kind == PartyFormationKind.Encounter)
                {
                    placed = TryGetEncounterOffset(slot, size, towardX, towardY, columnSpacing, out dx, out dy);
                    row = slot < 2 ? 0 : 1;
                }
                else
                {
                    placed = TryGetCarpetOffset(slot, size, columnSpacing, out dx, out dy);
                    row = slot < 2 ? 0 : slot - 1;
                }

                if (!placed)
                {
                    // Reached only when an offset is not finite although every input
                    // was: withdraw the slots already written rather than hand back
                    // part of a formation.
                    Array.Clear(buffer, 0, buffer.Length);
                    fault = PartyFormationFault.InvalidGeometry;
                    return false;
                }

                buffer[slot] = new PartyFormationSlot(orderedRoster[slot], slot, row, dx, dy);
            }

            count = size;
            return true;
        }

        /// <summary>
        /// The extent and centroid of the first <paramref name="count"/> slots, in
        /// the same anchor-relative offsets. A camera or name-tag pass that frames
        /// the whole party needs the box around everybody, not the position of the
        /// local player, or peers would frame different parts of one scene.
        ///
        /// Refuses a missing buffer, a count outside 1..4 or beyond the buffer, an
        /// unassigned slot and an offset that is not finite. A refusal leaves zeros.
        /// </summary>
        public static bool TryGetBounds(
            PartyFormationSlot[] slots,
            int count,
            out float minX,
            out float minY,
            out float maxX,
            out float maxY,
            out float centroidX,
            out float centroidY)
        {
            minX = 0f;
            minY = 0f;
            maxX = 0f;
            maxY = 0f;
            centroidX = 0f;
            centroidY = 0f;
            if (slots == null || count < 1 || count > MaxPartySize || count > slots.Length)
                return false;

            float lowX = 0f;
            float lowY = 0f;
            float highX = 0f;
            float highY = 0f;
            float sumX = 0f;
            float sumY = 0f;
            for (int i = 0; i < count; i++)
            {
                PartyFormationSlot slot = slots[i];
                if (!slot.IsAssigned || !IsFinite(slot.OffsetX) || !IsFinite(slot.OffsetY))
                    return false;

                if (i == 0 || slot.OffsetX < lowX) lowX = slot.OffsetX;
                if (i == 0 || slot.OffsetY < lowY) lowY = slot.OffsetY;
                if (i == 0 || slot.OffsetX > highX) highX = slot.OffsetX;
                if (i == 0 || slot.OffsetY > highY) highY = slot.OffsetY;
                sumX += slot.OffsetX;
                sumY += slot.OffsetY;
            }

            float meanX = sumX / count;
            float meanY = sumY / count;
            if (!IsFinite(meanX) || !IsFinite(meanY))
                return false;

            minX = lowX;
            minY = lowY;
            maxX = highX;
            maxY = highY;
            centroidX = meanX;
            centroidY = meanY;
            return true;
        }

        private static PartyFormationFault Validate(
            PartyFormationKind kind,
            IReadOnlyList<ulong> orderedRoster,
            float towardX,
            float towardY,
            float columnSpacing,
            PartyFormationSlot[] buffer,
            out int size)
        {
            size = 0;
            if (kind != PartyFormationKind.Encounter && kind != PartyFormationKind.HouseCarpet)
                return PartyFormationFault.UnknownKind;

            if (orderedRoster == null || orderedRoster.Count == 0)
                return PartyFormationFault.EmptyRoster;

            int members = orderedRoster.Count;
            if (members > MaxPartySize)
                return PartyFormationFault.CapacityExceeded;

            for (int i = 0; i < members; i++)
            {
                if (orderedRoster[i] == 0UL)
                    return PartyFormationFault.InvalidMember;
            }

            for (int i = 0; i < members; i++)
            {
                for (int j = i + 1; j < members; j++)
                {
                    if (orderedRoster[i] == orderedRoster[j])
                        return PartyFormationFault.DuplicateMember;
                }
            }

            for (int i = 1; i < members; i++)
            {
                if (orderedRoster[i - 1] > orderedRoster[i])
                    return PartyFormationFault.UnorderedRoster;
            }

            if (kind == PartyFormationKind.HouseCarpet && members < MinCarpetPartySize)
                return PartyFormationFault.UnsupportedPartySize;

            if (!IsUsableSpacing(columnSpacing))
                return PartyFormationFault.InvalidGeometry;

            if (kind == PartyFormationKind.Encounter)
            {
                float unitX;
                float unitY;
                if (!TryNormalizeToward(towardX, towardY, out unitX, out unitY))
                    return PartyFormationFault.InvalidGeometry;
            }

            if (buffer == null || buffer.Length < members)
                return PartyFormationFault.CapacityExceeded;

            size = members;
            return PartyFormationFault.None;
        }

        // Spelled out because the mod's net46 target has no built-in finiteness test.
        private static bool IsFinite(float value)
        {
            return !float.IsNaN(value) && !float.IsInfinity(value);
        }

        private static bool IsUsableSpacing(float spacing)
        {
            return IsFinite(spacing) && spacing > 0f;
        }
    }
}
