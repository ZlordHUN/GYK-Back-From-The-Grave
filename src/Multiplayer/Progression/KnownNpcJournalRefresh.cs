using System;
using System.Collections.Generic;
using System.Reflection;
using GraveyardKeeperCoop.Network;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>Dirty-driven presentation of committed Known NPC state, never a progression writer.</summary>
    internal sealed class KnownNpcJournalRefresh : MonoBehaviour
    {
        private const int MaxNpcs = 256, MaxTasksPerNpc = 128, MaxTasks = 4096;
        private static readonly FieldInfo LinkedNpc = typeof(NPCItemGUI).GetField("_linked_npc", BindingFlags.Instance | BindingFlags.NonPublic);
        private static ulong revision;
        private static int trackedViews;
        private View view;
        private ulong observed;
        private bool updating, counted;
        private object openGeneration = new object();

        internal sealed class OpenScope
        {
            internal NPCsListGUI Gui;
            internal KnownNpcJournalRefresh Refresh;
            internal object Generation;
            internal ulong BeforeRevision;
            internal bool Counted;
            internal MainGame Game;
            internal GameSave Save;
            internal WorldGameObject Player;
            internal Item PlayerData;
            internal GUIElements Elements;
            internal OnlineCoopManager Coop;
            internal object World;

            internal bool Current() => MainGame.game_started && Game != null && ReferenceEquals(MainGame.me, Game) &&
                Save != null && ReferenceEquals(Game.save, Save) && Player != null && ReferenceEquals(Game.player, Player) &&
                PlayerData != null && ReferenceEquals(Player.data, PlayerData) && World != null && ReferenceEquals(WorldMap.objs, World) &&
                Coop != null && ReferenceEquals(OnlineCoopManager.Instance, Coop) && Coop.IsOnlineCoopEnabled &&
                Elements != null && ReferenceEquals(Game.gui_elements, Elements) && ReferenceEquals(Elements.npcs_list, Gui);
        }

        // Snapshot publication calls this in its commit path: no allocation,
        // renderer, native lookup, script, network send or retained owner graph.
        internal static void NotifyPublished(KnownNPCList owner)
        {
            if (owner != null && ReferenceEquals(MainGame.me?.save?.known_npcs, owner))
                unchecked { revision++; }
        }

        internal static OpenScope OnOpening(NPCsListGUI gui)
        {
            if (gui == null) return null;
            var game = MainGame.me;
            var scope = new OpenScope { Gui = gui, Game = game, Save = game?.save, Player = game?.player,
                PlayerData = game?.player?.data, Elements = game?.gui_elements, Coop = OnlineCoopManager.Instance,
                World = WorldMap.objs, BeforeRevision = revision };
            var refresh = gui.GetComponent<KnownNpcJournalRefresh>();
            refresh?.Retire();
            if (!scope.Current()) return null;
            if (refresh == null) refresh = gui.gameObject.AddComponent<KnownNpcJournalRefresh>();
            if (!scope.Current()) return null;
            trackedViews++;
            scope.Refresh = refresh; scope.Generation = refresh.openGeneration; scope.Counted = true;
            return scope;
        }

        internal static void OnOpened(OpenScope scope, bool originalRan)
        {
            if (!originalRan || scope?.Refresh == null || !scope.Current() ||
                !ReferenceEquals(scope.Refresh.openGeneration, scope.Generation)) return;
            scope.Refresh.Bind(scope);
        }

        internal static void EndOpen(OpenScope scope, Exception error)
        {
            if (scope == null) return;
            if (scope.Counted) { scope.Counted = false; trackedViews--; }
            if (error != null && scope.Refresh != null && ReferenceEquals(scope.Refresh.openGeneration, scope.Generation))
                scope.Refresh.Retire();
        }

        internal static void OnHiding(BaseGUI gui)
        {
            if (!(gui is NPCsListGUI journal)) return;
            journal.GetComponent<KnownNpcJournalRefresh>()?.Retire();
        }

        private void Bind(OpenScope scope)
        {
            try
            {
                var candidate = new View(this, scope.Gui);
                if (!scope.Current() || !ReferenceEquals(openGeneration, scope.Generation) || !candidate.Current()) return;
                view = candidate;
                observed = scope.BeforeRevision;
                if (!counted) { counted = true; trackedViews++; }
            }
            catch (Exception) { }
        }

        internal void Retire()
        {
            view = null;
            openGeneration = new object();
            if (counted) { counted = false; trackedViews--; }
        }
        private void OnDisable() => Retire();
        private void OnDestroy() => Retire();
        private void LateUpdate() => Tick();

        internal void Tick()
        {
            var current = view;
            if (current == null || updating) return;
            if (!current.Current()) { Retire(); return; }
            if (observed == revision) return;
            ulong requested = revision;
            // Consume stable failures too. A malformed model/native exception
            // must not turn this dirty-driven operation into a per-frame scan.
            observed = requested;
            updating = true;
            try { Refresh(current, requested); }
            catch (Exception ex)
            {
                CoopMod.Logger.LogDebug("[KnownNpcJournal] Refresh skipped: " + ex.Message);
            }
            finally { updating = false; }
        }

        internal sealed class Mutation
        {
            internal MainGame Game;
            internal GameSave Save;
            internal KnownNPCList Owner;
            internal List<KnownNPC> Members;
            internal int Count;
            internal KnownNPC Npc;
            internal List<KnownNPC.TaskState> Tasks;
            internal KnownNPC.TaskState Task;
            internal KnownNPC.TaskState.State State;
            internal string TaskId;
            internal int TaskCount;
            internal bool Finished;
        }

        internal static Mutation BeginList(KnownNPCList owner)
        {
            var game = MainGame.me;
            if (trackedViews == 0 || OnlineCoopManager.Instance?.IsOnlineCoopEnabled != true || owner?.npcs == null ||
                !ReferenceEquals(game?.save?.known_npcs, owner)) return null;
            return new Mutation { Game = game, Save = game.save, Owner = owner, Members = owner.npcs, Count = owner.npcs.Count };
        }

        internal static Mutation BeginTask(KnownNPC npc, string taskId)
        {
            if (trackedViews == 0 || OnlineCoopManager.Instance?.IsOnlineCoopEnabled != true) return null;
            var owner = MainGame.me?.save?.known_npcs;
            if (npc?.tasks == null || owner?.npcs == null || owner.npcs.Count > MaxNpcs ||
                !owner.npcs.Contains(npc) || npc.tasks.Count > MaxTasksPerNpc) return null;
            var result = BeginList(owner);
            if (result == null) return null;
            result.Npc = npc; result.Tasks = npc.tasks; result.TaskId = taskId; result.TaskCount = npc.tasks.Count;
            foreach (var task in npc.tasks)
                if (task != null && string.Equals(task.id, taskId, StringComparison.Ordinal))
                { result.Task = task; result.State = task.state; break; }
            return result;
        }

        internal static void EndMutation(Mutation before)
        {
            if (before == null || before.Finished) return;
            before.Finished = true;
            if (!ReferenceEquals(MainGame.me, before.Game) ||
                !ReferenceEquals(before.Game.save, before.Save) || !ReferenceEquals(before.Save.known_npcs, before.Owner) ||
                before.Owner.npcs == null) return;
            bool changed = !ReferenceEquals(before.Members, before.Owner.npcs) || before.Count != before.Owner.npcs.Count;
            if (before.Npc != null)
            {
                if (before.Owner.npcs.Count > MaxNpcs || !before.Owner.npcs.Contains(before.Npc) || before.Npc.tasks == null) return;
                changed |= !ReferenceEquals(before.Tasks, before.Npc.tasks) || before.TaskCount != before.Npc.tasks.Count ||
                    (before.Task != null && before.Task.state != before.State);
            }
            if (changed) NotifyPublished(before.Owner);
        }

        private sealed class View
        {
            internal readonly KnownNpcJournalRefresh Refresh;
            internal readonly NPCsListGUI Gui;
            internal readonly NPCItemGUI Prefab;
            internal readonly UIScrollView Scroll;
            internal readonly UIPanel Panel;
            internal readonly UIGrid Grid;
            internal readonly Transform Parent;
            internal readonly MainGame Game;
            internal readonly GameSave Save;
            internal readonly WorldGameObject Player;
            internal readonly Item PlayerData;
            private readonly GUIElements elements;
            private readonly OnlineCoopManager coop;
            private readonly object world;
            private readonly object generation;

            internal View(KnownNpcJournalRefresh refresh, NPCsListGUI gui)
            {
                Refresh = refresh; Gui = gui; Prefab = gui.prefab; Scroll = gui.scroll;
                Panel = Scroll?.panel; Grid = gui.GetComponentInChildren<UIGrid>();
                Parent = Prefab?.transform.parent;
                Game = MainGame.me; Save = Game?.save; Player = Game?.player; PlayerData = Player?.data;
                elements = GUIElements.me; coop = OnlineCoopManager.Instance; world = WorldMap.objs;
                generation = refresh.openGeneration;
            }

            internal bool Current() => Refresh != null && ReferenceEquals(Refresh.openGeneration, generation) &&
                (Refresh.view == null || ReferenceEquals(Refresh.view, this)) &&
                Game != null && MainGame.game_started && ReferenceEquals(MainGame.me, Game) &&
                Save != null && ReferenceEquals(Game.save, Save) && Player != null && ReferenceEquals(Game.player, Player) &&
                PlayerData != null && ReferenceEquals(Player.data, PlayerData) && world != null && ReferenceEquals(WorldMap.objs, world) &&
                coop != null && ReferenceEquals(OnlineCoopManager.Instance, coop) && coop.IsOnlineCoopEnabled &&
                elements != null && ReferenceEquals(GUIElements.me, elements) && ReferenceEquals(Game.gui_elements, elements) &&
                Gui != null && ReferenceEquals(elements.npcs_list, Gui) && Gui.is_shown && Gui.gameObject.activeInHierarchy &&
                Prefab != null && ReferenceEquals(Gui.prefab, Prefab) && Parent != null && ReferenceEquals(Prefab.transform.parent, Parent) &&
                Scroll != null && ReferenceEquals(Gui.scroll, Scroll) && Panel != null && ReferenceEquals(Scroll.panel, Panel) &&
                Grid != null && WithinJournal(Grid.transform, Gui.transform) && WithinJournal(Parent, Gui.transform) &&
                ReferenceEquals(Refresh.openGeneration, generation) && ReferenceEquals(MainGame.me, Game) &&
                ReferenceEquals(Game.save, Save) && ReferenceEquals(Game.player, Player) &&
                ReferenceEquals(Player.data, PlayerData) && ReferenceEquals(WorldMap.objs, world);

            private static bool WithinJournal(Transform child, Transform journal)
            {
                for (int depth = 0; child != null && depth < 64; depth++, child = child.parent)
                    if (ReferenceEquals(child, journal)) return true;
                return false;
            }
        }

        private sealed class Row
        {
            internal KnownNPC Source;
            internal string Id;
            internal List<KnownNPC.TaskState> TaskList;
            internal KnownNPC.TaskState[] Sources;
            internal KnownNPC.TaskState[] Tasks;
            internal ObjectDefinition Definition;
            internal int Order, Index;
            internal bool Visible;
        }

        private sealed class Model
        {
            internal readonly KnownNPCList Owner;
            internal readonly List<KnownNPC> Members;
            internal readonly Row[] Rows;
            internal Model(KnownNPCList owner)
            {
                Owner = owner; Members = owner?.npcs;
                if (Members == null || Members.Count > MaxNpcs) throw new InvalidOperationException("Invalid NPC list bound.");
                Rows = new Row[Members.Count];
                int taskCount = 0;
                for (int i = 0; i < Rows.Length; i++)
                {
                    var npc = Members[i];
                    if (npc == null || string.IsNullOrEmpty(npc.npc_id) || npc.tasks == null ||
                        npc.tasks.Count > MaxTasksPerNpc || (taskCount += npc.tasks.Count) > MaxTasks)
                        throw new InvalidOperationException("Invalid NPC/task record.");
                    var row = new Row { Source = npc, Id = npc.npc_id, TaskList = npc.tasks,
                        Sources = npc.tasks.ToArray(), Tasks = new KnownNPC.TaskState[npc.tasks.Count], Index = i };
                    for (int j = 0; j < row.Tasks.Length; j++)
                    {
                        var task = row.Sources[j];
                        if (task == null || string.IsNullOrEmpty(task.id)) throw new InvalidOperationException("Invalid task record.");
                        row.Tasks[j] = new KnownNPC.TaskState { id = task.id, state = task.state };
                    }
                    Rows[i] = row;
                }
            }

            internal bool Current(View view)
            {
                if (!ReferenceEquals(view.Save.known_npcs, Owner) || !ReferenceEquals(Owner.npcs, Members) || Members.Count != Rows.Length) return false;
                for (int i = 0; i < Rows.Length; i++)
                {
                    var row = Rows[i];
                    if (!ReferenceEquals(Members[i], row.Source) || row.Source.npc_id != row.Id ||
                        !ReferenceEquals(row.Source.tasks, row.TaskList) || row.TaskList.Count != row.Tasks.Length) return false;
                    for (int j = 0; j < row.Tasks.Length; j++)
                        if (!ReferenceEquals(row.TaskList[j], row.Sources[j]) || row.Sources[j].id != row.Tasks[j].id ||
                            row.Sources[j].state != row.Tasks[j].state) return false;
                }
                return true;
            }
        }

        private static void Refresh(View view, ulong requested)
        {
            bool Current() => view.Current() && ReferenceEquals(view.Refresh.view, view) && revision == requested;
            if (!Current() || LinkedNpc == null) return;
            var model = new Model(view.Save.known_npcs);
            var rows = new List<Row>(model.Rows);
            foreach (var row in rows)
            {
                if (!Current()) return;
                row.Definition = GameBalance.me.GetDataOrNull<ObjectDefinition>(row.Id);
                if (!Current()) return;
                row.Order = row.Id == "player" ? 0 : row.Definition == null ? 999999 : row.Definition.sort_n;
                row.Visible = row.Id == "player" || (row.Definition != null && row.Definition.IsRelationVisible() &&
                    !row.Id.StartsWith("worker_zombie", StringComparison.Ordinal));
                if (!Current()) return;
            }
            rows.Sort((a, b) => { int order = a.Order.CompareTo(b.Order); return order == 0 ? a.Index.CompareTo(b.Index) : order; });
            if (!Current() || !model.Current(view)) return;
            var stage = new GameObject("GYKMP journal staging");
            stage.SetActive(false);
            var cards = new List<NPCItemGUI>();
            var old = new List<OldCard>();
            bool committed = false, oldDetached = false;
            Vector3 scrollPosition = view.Scroll.transform.localPosition, gridPosition = view.Grid.transform.localPosition;
            Vector2 clipOffset = view.Panel.clipOffset;
            try
            {
                foreach (var row in rows)
                {
                    if (!row.Visible) continue;
                    if (!Current()) return;
                    var card = view.Prefab.Copy(stage.transform, false, "GYKMP NPC " + cards.Count.ToString("D4"));
                    if (card == null) throw new InvalidOperationException("NPC card prefab is unavailable.");
                    cards.Add(card);
                    if (!Current()) return;
                    Paint(card, row, view, Current);
                    if (!Current()) return;
                }
                if (!Current() || !model.Current(view)) return;
                foreach (var card in view.Parent.GetComponentsInChildren<NPCItemGUI>(true))
                {
                    if (card == null || ReferenceEquals(card, view.Prefab)) continue;
                    if (!ReferenceEquals(card.transform.parent, view.Parent)) continue;
                    if (old.Count >= MaxNpcs) throw new InvalidOperationException("NPC card bound exceeded.");
                    old.Add(new OldCard(card));
                }
                oldDetached = true;
                foreach (var prior in old)
                {
                    if (!Current()) return;
                    prior.Retiring = true;
                    prior.Card.gameObject.SetActive(false);
                    if (!Current()) return;
                    prior.Card.transform.SetParent(stage.transform, false);
                }
                for (int i = 0; i < cards.Count; i++)
                {
                    var card = cards[i];
                    if (!Current()) return;
                    card.transform.SetParent(view.Parent, false);
                    if (!Current()) return;
                    if (ReferenceEquals(view.Parent, view.Grid.transform))
                        card.transform.localPosition = new Vector3(i, -i, 0f);
                    card.gameObject.SetActive(true);
                    if (!Current()) return;
                    card.table.ClearHashes();
                    card.table.Reposition();
                    if (!Current()) return;
                }
                if (!Current() || !model.Current(view)) return;
                view.Grid.Reposition();
                if (!Current()) return;
                // Keep the native grid configuration. Disable only animations
                // created on this pass's owned cards, snapping to their computed
                // targets without invoking SpringPosition.onFinished callbacks.
                foreach (var card in cards)
                {
                    if (!ReferenceEquals(card.transform.parent, view.Grid.transform)) continue;
                    var spring = card.GetComponent<SpringPosition>();
                    if (!Current()) return;
                    if (spring == null || !spring.enabled) continue;
                    if (spring.worldSpace) card.transform.position = spring.target;
                    else card.transform.localPosition = spring.target;
                    spring.enabled = false;
                    if (!Current()) return;
                }
                view.Grid.transform.localPosition = gridPosition;
                RestoreScroll(view, scrollPosition, clipOffset, Current);
                if (!Current() || !model.Current(view)) return;
                committed = true;
            }
            finally
            {
                try
                {
                    if (!committed)
                    {
                        foreach (var card in cards) Remove(card?.gameObject);
                        if (oldDetached && view.Current() && ReferenceEquals(view.Refresh.view, view))
                        {
                            foreach (var prior in old)
                            {
                                if (!view.Current() || !ReferenceEquals(view.Refresh.view, view)) break;
                                if (prior.Retiring) prior.Restored = prior.Restore(view.Parent,
                                    () => view.Current() && ReferenceEquals(view.Refresh.view, view));
                            }
                            if (view.Current() && ReferenceEquals(view.Refresh.view, view))
                            {
                                view.Grid.transform.localPosition = gridPosition;
                                RestoreScroll(view, scrollPosition, clipOffset, () => view.Current() && ReferenceEquals(view.Refresh.view, view));
                            }
                        }
                    }
                }
                finally
                {
                    try
                    {
                        foreach (var prior in old)
                            if (committed || (prior.Retiring && !prior.Restored) ||
                                (oldDetached && (!view.Current() || !ReferenceEquals(view.Refresh.view, view))))
                                Remove(prior.Card?.gameObject);
                    }
                    finally { Remove(stage); }
                }
            }
        }

        private static void Paint(NPCItemGUI card, Row row, View view, Func<bool> current)
        {
            if (card.quest_prefab == null || card.table == null) throw new InvalidOperationException("NPC task prefab is unavailable.");
            card.quest_prefab.gameObject.SetActive(false);
            if (!current()) return;
            // Destroy entire old task objects, including their UILabels; never
            // use NPCItemGUI.Draw's component-only destruction or relation repair.
            foreach (var old in card.GetComponentsInChildren<NPCListQuestText>(true))
            {
                if (old == null || ReferenceEquals(old, card.quest_prefab)) continue;
                Remove(old.gameObject);
                if (!current()) return;
            }
            LinkedNpc.SetValue(card, row.Source);
            foreach (var task in row.Tasks)
            {
                if (task.state == KnownNPC.TaskState.State.Complete) continue;
                var text = card.quest_prefab.Copy(null, true, "");
                if (!current()) return;
                text.Draw(task);
                if (!current()) return;
            }
            card.npc_name.text = GJL.L(row.Id); if (!current()) return;
            card.npc_descr.text = GJL.L("desc_" + row.Id); if (!current()) return;
            card.top_icon_txt.text = row.Definition == null ? "" : row.Definition.day_icon; if (!current()) return;
            string relationId = string.IsNullOrEmpty(row.Definition?.npc_alias) ? row.Id : row.Definition.npc_alias;
            int relation = Math.Max(0, Math.Min(100, view.Player.GetParamInt("_rel_" + relationId)));
            if (!current()) return;
            card.relation_txt.text = relation.ToString(); if (!current()) return;
            card.relation_pb.value = relation / 100f; if (!current()) return;
            card.npc_descr.ProcessText(false, true); if (!current()) return;
            card.npc_name.ProcessText(false, true); if (!current()) return;
            card.char_spr.sprite2D = EasySpritesCollection.GetSprite("char_" + relationId, false, ""); if (!current()) return;
            card.go_relation.SetActive(row.Id != "player");
        }

        private sealed class OldCard
        {
            internal readonly NPCItemGUI Card;
            internal bool Retiring, Restored;
            private readonly Vector3 position;
            private readonly bool active;
            private readonly int sibling;
            internal OldCard(NPCItemGUI card)
            { Card = card; position = card.transform.localPosition; active = card.gameObject.activeSelf; sibling = card.transform.GetSiblingIndex(); }
            internal bool Restore(Transform parent, Func<bool> current)
            {
                if (Card == null || !current()) return false;
                Card.transform.SetParent(parent, false);
                if (!current()) return false;
                Card.transform.SetSiblingIndex(sibling);
                Card.transform.localPosition = position;
                Card.gameObject.SetActive(active);
                return current();
            }
        }

        private static void RestoreScroll(View view, Vector3 position, Vector2 offset, Func<bool> current)
        {
            if (!current()) return;
            view.Scroll.transform.localPosition = position;
            view.Panel.clipOffset = offset;
            if (!current()) return;
            view.Scroll.InvalidateBounds();
            view.Scroll.RestrictWithinBounds(true);
            if (!current()) return;
            view.Scroll.UpdateScrollbars(true);
        }

        private static void Remove(GameObject owned)
        {
            if (owned == null) return;
            try { owned.SetActive(false); } catch (Exception) { }
            try { owned.transform.SetParent(null, false); } catch (Exception) { }
            try { NGUITools.Destroy(owned); } catch (Exception) { }
        }
    }
}
