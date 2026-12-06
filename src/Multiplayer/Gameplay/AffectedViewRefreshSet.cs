using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    // The kinds of open window a canonical change can make stale. The set
    // redraws only windows of these kinds that are still open.
    internal enum AffectedViewKind
    {
        OpenChest = 1,
        Ingredients = 2,
        CraftQueue = 3,
        AutopsyChoices = 4
    }

    // One opening of the chest window. BaseGUI.Open and BaseGUI.Hide each write
    // a frame counter on every call, so the singleton ChestGUI gets a new value
    // when the same chest or another one is opened again, even between two
    // Update ticks. The hide frame separates a close and reopen that both
    // happened in the frame of the last tick from the opening seen then.
    internal static class LocalChestOpening
    {
        internal static long FromFrames(int openFrame, int hideFrame) =>
            ((long)openFrame << 32) | (uint)hideFrame;
    }

    // A one-entry presentation request for local-player inventory changes while a
    // chest is open. A notification hook states only which opening of the
    // window is live; the open chest is read on Update, before any redraw.
    internal readonly struct LocalChestPanelRefreshBinding
    {
        internal LocalChestPanelRefreshBinding(
            object window,
            long opening,
            object chest,
            long targetId,
            object actor,
            object session,
            ulong characterSessionGeneration,
            object validationContext)
        {
            Window = window;
            Opening = opening;
            Chest = chest;
            TargetId = targetId;
            Actor = actor;
            Session = session;
            CharacterSessionGeneration = characterSessionGeneration;
            ValidationContext = validationContext;
        }

        internal object Window { get; }
        internal long Opening { get; }

        // Null until an Update has read the open chest for this opening.
        internal object Chest { get; }
        internal long TargetId { get; }
        internal object Actor { get; }
        internal object Session { get; }
        internal ulong CharacterSessionGeneration { get; }
        internal object ValidationContext { get; }

        // A request names the window opening, the keeper and the session.
        internal bool IsValid => Window != null && Actor != null &&
            Session != null && ValidationContext != null;

        // A witness that admits a bound request also names the exact open chest.
        internal bool IsBound => IsValid && Chest != null && TargetId > 0L;

        // The same opening of the same window for the same keeper and session.
        internal bool SameOpening(LocalChestPanelRefreshBinding other) =>
            IsValid && other.IsValid &&
            ReferenceEquals(Window, other.Window) &&
            Opening == other.Opening &&
            ReferenceEquals(Actor, other.Actor) &&
            ReferenceEquals(Session, other.Session) &&
            CharacterSessionGeneration == other.CharacterSessionGeneration;

        internal LocalChestPanelRefreshBinding WithValidationContext(object context) =>
            new LocalChestPanelRefreshBinding(
                Window, Opening, Chest, TargetId, Actor, Session,
                CharacterSessionGeneration, context);
    }

    internal sealed class LocalChestPanelRefreshQueue
    {
        private LocalChestPanelRefreshBinding observed;
        private LocalChestPanelRefreshBinding pending;
        private bool hasObserved;
        private bool hasPending;

        internal bool HasObserved => hasObserved;
        internal bool HasPending => hasPending;
        internal LocalChestPanelRefreshBinding Observed => observed;

        internal void Observe(LocalChestPanelRefreshBinding binding)
        {
            if (!binding.IsBound)
            {
                Clear();
                return;
            }

            observed = binding;
            hasObserved = true;
        }

        // Keep the target/window witness stable while advancing the session
        // validation point on inexpensive steady-state Update ticks.
        internal void UpdateValidationContext(object context)
        {
            if (hasObserved && context != null)
                observed = observed.WithValidationContext(context);
        }

        // A window first opened, and mutated, between two Updates has no
        // witness yet. Its request is admitted as well and states the live
        // opening alone: Update validates it against the chest it reads at
        // dispatch, as it does for a request made after a switch to another
        // chest. Refusing it would leave the first gain invisible until the
        // next mutation.
        internal bool Request(LocalChestPanelRefreshBinding live)
        {
            if (!live.IsValid || (hasObserved &&
                (!ReferenceEquals(observed.Actor, live.Actor) ||
                 !ReferenceEquals(observed.Session, live.Session) ||
                 observed.CharacterSessionGeneration != live.CharacterSessionGeneration)))
                return false;

            // One pending redraw covers any number of local mutations until the
            // next Update. A witness of the opening that is live now keeps the
            // exact binding that admitted them. Another chest, or the same one,
            // may have been opened since the last Update: the request then names
            // that opening alone, and Update reads its chest before any redraw.
            pending = hasObserved && observed.SameOpening(live) ? observed : live;
            hasPending = true;
            return true;
        }

        // Clears before redraw so mutations raised by FullRedrawPanels may queue
        // one fresh request for the next Update.
        internal bool TryTake(out LocalChestPanelRefreshBinding binding)
        {
            binding = pending;
            bool taken = hasPending;
            pending = default(LocalChestPanelRefreshBinding);
            hasPending = false;
            return taken;
        }

        // A request may only redraw the opening it was made in. A bound request
        // also keeps its exact chest.
        internal static bool MatchesCurrent(
            LocalChestPanelRefreshBinding requested,
            LocalChestPanelRefreshBinding current)
        {
            if (!requested.IsValid || !current.IsBound ||
                !requested.SameOpening(current))
                return false;

            return !requested.IsBound ||
                (ReferenceEquals(requested.Chest, current.Chest) &&
                 requested.TargetId == current.TargetId);
        }

        internal void Clear()
        {
            observed = default(LocalChestPanelRefreshBinding);
            pending = default(LocalChestPanelRefreshBinding);
            hasObserved = false;
            hasPending = false;
        }
    }

    // What keeps the controller focus across ChestGUI.FullRedrawPanels. The
    // native method gives a numeric index precedence over the selected item.
    // Only a focus without a selected item, an empty cell or a custom widget,
    // passes its index. A selected item is left to the native method, which
    // resolves it by identity in its original panel once it has rebuilt both:
    // one focus call, and no other cell focused first when the list has
    // shifted. An item that an update has replaced or removed is not found,
    // and the game then focuses its first cell. The index read before the
    // redraw is restored instead, as long as the rebuilt list still has it,
    // on an active item.
    internal readonly struct OpenChestPanelFocus
    {
        internal OpenChestPanelFocus(
            bool controllerFocus,
            int focusedIndex,
            object selectedPanel,
            object selectedItem)
        {
            ControllerFocus = controllerFocus;
            FocusedIndex = focusedIndex;
            SelectedPanel = selectedPanel;
            SelectedItem = selectedItem;
        }

        internal bool ControllerFocus { get; }
        internal int FocusedIndex { get; }

        // The panel that had the focus and its non-empty item, both read
        // before the redraw. Both are null when there was no such item: an
        // empty cell, a custom widget, the keyboard, or a lookup the game
        // does not expose.
        internal object SelectedPanel { get; }
        internal object SelectedItem { get; }

        internal bool HasSelectedItem => SelectedPanel != null && SelectedItem != null;

        // The index is applied to the rebuilt cells. A selected item is left
        // to the native method instead, and the keyboard has none to pass.
        internal int FullRedrawArgument =>
            ControllerFocus && !HasSelectedItem ? FocusedIndex : -1;

        // After the native redraw: the selected item was not found again in
        // its original panel, and the rebuilt list still has the index that
        // was read before the redraw, on an active item. Null when the list
        // has no item there. The native index branch focuses nothing when
        // the item there is inactive, which would undo the first-cell focus
        // the game has just set.
        internal bool RestoresIndex(bool foundInPanel, bool? itemAtIndexIsActive) =>
            HasSelectedItem && !foundInPanel && itemAtIndexIsActive == true;
    }

    internal readonly struct AffectedViewKey : IEquatable<AffectedViewKey>
    {
        internal AffectedViewKey(AffectedViewKind kind, long targetId)
        {
            Kind = kind;
            TargetId = targetId;
        }

        internal AffectedViewKind Kind { get; }
        internal long TargetId { get; }

        public bool Equals(AffectedViewKey other) => Kind == other.Kind && TargetId == other.TargetId;
        public override bool Equals(object obj) => obj is AffectedViewKey other && Equals(other);
        public override int GetHashCode() => unchecked(((int)Kind * 397) ^ TargetId.GetHashCode());
        public override string ToString() => Kind + ":" + TargetId;
    }

    // The native window seam. The game implementation lives in the mod only;
    // portable suites pass doubles. Nothing behind this seam writes game state.
    internal interface IAffectedViewWindows
    {
        // The window instance currently open for this key (same kind and target), or null.
        object OpenWindow(AffectedViewKey key);

        // The local actor that owns the open windows, or null when none is known.
        object LocalActor();

        // Redraws the given window of the given key. Called at most once per flush.
        void Redraw(AffectedViewKey key, object window);
    }

    // Used until the game's window seam is installed: nothing is open, nothing is redrawn.
    internal sealed class InertAffectedViewWindows : IAffectedViewWindows
    {
        public object OpenWindow(AffectedViewKey key) => null;
        public object LocalActor() => null;
        public void Redraw(AffectedViewKey key, object window) { }
    }

    internal sealed class AffectedViewRefreshSet
    {
        private sealed class Entry
        {
            internal AffectedViewKey Key;
            internal object Window;
            internal object Actor;
        }

        private readonly List<Entry> entries = new List<Entry>();
        private readonly Dictionary<AffectedViewKey, Entry> byKey = new Dictionary<AffectedViewKey, Entry>();

        internal int Count => entries.Count;

        internal bool Contains(AffectedViewKey key) => byKey.ContainsKey(key);

        // The first queued target id of this kind, or 0 when none is queued.
        internal long FirstTargetOf(AffectedViewKind kind)
        {
            foreach (Entry entry in entries)
            {
                if (entry.Key.Kind == kind) return entry.Key.TargetId;
            }
            return 0L;
        }

        // Queues one refresh. A key already queued is coalesced: it keeps its place
        // and takes the window and actor captured by this call. Returns false, and
        // queues nothing, when no window is given.
        internal bool Queue(AffectedViewKey key, object window, object actor)
        {
            if (window == null) return false;
            if (byKey.TryGetValue(key, out Entry existing))
            {
                existing.Window = window;
                existing.Actor = actor;
                return true;
            }
            var entry = new Entry { Key = key, Window = window, Actor = actor };
            entries.Add(entry);
            byKey[key] = entry;
            return true;
        }

        // Redraws each queued view once, in queue order, then empties the set.
        // A view runs only if the same window instance is still open for the same
        // key and the same local actor; otherwise it is dropped. Returns the number
        // of redraws performed.
        internal int Flush(IAffectedViewWindows windows)
        {
            if (entries.Count == 0) return 0;
            var pending = entries.ToArray();
            entries.Clear();
            byKey.Clear();
            if (windows == null) return 0;

            int redraws = 0;
            foreach (Entry entry in pending)
            {
                object open = windows.OpenWindow(entry.Key);
                if (open == null || !ReferenceEquals(open, entry.Window)) continue;
                if (!ReferenceEquals(windows.LocalActor(), entry.Actor)) continue;
                windows.Redraw(entry.Key, open);
                redraws++;
            }
            return redraws;
        }

        internal void Clear()
        {
            entries.Clear();
            byKey.Clear();
        }
    }
}
