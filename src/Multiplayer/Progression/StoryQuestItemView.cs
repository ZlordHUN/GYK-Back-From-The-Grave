using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer.Persistence;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The read side of the story-item record in this process: what the story holds and has used up, as
    /// the local reconciliation follows it. On the host it is the live record the host's judge keeps; on a
    /// member it is the latest record frame the host sent. It is session state, replaced whole and never
    /// edited, and empty until the host has said anything.
    /// </summary>
    internal static class StoryQuestItemView
    {
        private static volatile StoryQuestItemRecord current;

        /// <summary>The record the reconciliation follows; null before the host has sent one.</summary>
        internal static StoryQuestItemRecord Read() => current;

        /// <summary>Sets the record unconditionally (the host after one of its own changes).</summary>
        internal static void Install(StoryQuestItemRecord record) => current = record;

        /// <summary>
        /// Installs a record a member received, unless it is older than the one already held for the same
        /// campaign: frames can arrive late, and a record frame is the whole truth at its revision.
        /// </summary>
        internal static bool TryInstallNewer(StoryQuestItemRecord record)
        {
            if (record == null) return false;
            StoryQuestItemRecord held = current;
            if (held != null && held.CampaignId == record.CampaignId && record.Revision <= held.Revision)
                return false;
            current = record;
            return true;
        }

        internal static void Clear() => current = null;
    }

    /// <summary>
    /// A member's unsent and unacknowledged reports to the host. A report is state, not an event: the
    /// member keeps it and repeats it with capped backoff until the host's record frame names a sequence
    /// at or above it. The queue is bounded by capacity, not by time. The host ignores a sequence it already
    /// processed, so a late repeat is harmless. Reports leave in the order they were made, because a consumption only makes
    /// sense after the acquisition it follows.
    /// </summary>
    internal sealed class StoryQuestItemOutbox
    {
        internal const int Capacity = 64;
        internal const float ResendBaseSeconds = 2f;

        internal sealed class Entry
        {
            internal string ItemId;
            internal StoryQuestItemTransition Transition;
            internal ulong Sequence;
            internal int Attempts;
            internal float NextSendAt;
        }

        private readonly List<Entry> entries = new List<Entry>();
        private ulong nextSequence;

        /// <param name="firstSequence">
        /// Where this member's sequence numbers start. It must rise from one run of the game to the next
        /// (the host keeps each member's last sequence for the whole session), so the caller derives it from
        /// the clock; tests give a plain number.
        /// </param>
        internal StoryQuestItemOutbox(ulong firstSequence)
        {
            nextSequence = firstSequence == 0UL ? 1UL : firstSequence;
        }

        internal int Count => entries.Count;

        internal Entry Get(int index) => entries[index];

        internal bool HasPending(string itemId)
        {
            for (int i = 0; i < entries.Count; i++)
                if (string.Equals(entries[i].ItemId, itemId, StringComparison.Ordinal)) return true;
            return false;
        }

        /// <summary>Queues one report, due now. False when the outbox is full or the report is not valid.</summary>
        internal bool TryEnqueue(string itemId, StoryQuestItemTransition transition, float now, out ulong sequence)
        {
            sequence = 0UL;
            if (!StoryQuestItemRecord.IsValidItemId(itemId) || entries.Count >= Capacity ||
                (transition != StoryQuestItemTransition.Acquired && transition != StoryQuestItemTransition.Consumed))
                return false;
            // The same report twice in a row is one report.
            for (int i = entries.Count - 1; i >= 0; i--)
            {
                if (!string.Equals(entries[i].ItemId, itemId, StringComparison.Ordinal)) continue;
                if (entries[i].Transition == transition)
                {
                    sequence = entries[i].Sequence;
                    return true;
                }
                break;
            }
            sequence = nextSequence++;
            entries.Add(new Entry { ItemId = itemId, Transition = transition, Sequence = sequence, NextSendAt = now });
            return true;
        }

        /// <summary>The host has processed every report up to and including this sequence.</summary>
        internal int Acknowledge(ulong sequence)
        {
            int removed = entries.RemoveAll(entry => entry.Sequence <= sequence);
            return removed;
        }

        /// <summary>
        /// Sends only the due prefix, oldest first. A delayed oldest report blocks later transitions until
        /// it is retried or acknowledged, so the host can never acknowledge a later sequence across a gap.
        /// Reports remain bounded by queue capacity and retry indefinitely with capped backoff until acked.
        /// </summary>
        internal List<Entry> TakeDue(float now)
        {
            var due = new List<Entry>();
            for (int i = 0; i < entries.Count; i++)
            {
                Entry entry = entries[i];
                if (entry.NextSendAt > now) break;
                entry.Attempts++;
                entry.NextSendAt = now + ResendBaseSeconds * (1 << Math.Min(entry.Attempts - 1, 4));
                due.Add(entry);
            }
            return due;
        }

        internal void Clear() => entries.Clear();
    }
}
