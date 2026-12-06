using System.Collections.Generic;
using GraveyardKeeperCoop.UI;

namespace GraveyardKeeperCoop.Utils
{
    /// <summary>
    /// Centralized chat message manager that syncs messages between lobby chat and in-game chat
    /// </summary>
    public static class ChatManager
    {
        private const int MAX_MESSAGES = 100; // Keep more history than what's displayed

        // Records, not strings: the sender known at delivery stays with the
        // line, so no view has to infer an owner from a display name.
        private static readonly ChatHistoryStore history = new ChatHistoryStore(MAX_MESSAGES);

        /// <summary>
        /// Add a message to the global chat history and notify all listeners
        /// </summary>
        public static void AddMessage(string message)
        {
            AddRecord(ChatMessageRecord.FromLegacy(message));
        }

        /// <summary>
        /// Add a line typed on this machine. The Steam ID must be the local
        /// account's; it is retained with the line and is never derived from
        /// the name.
        /// </summary>
        public static ChatMessageRecord AddPlayerMessage(ulong senderSteamId, string name, string body)
        {
            ChatMessageRecord record = ChatMessageRecord.Player(senderSteamId, name, body);
            AddRecord(record);
            return record;
        }

        /// <summary>
        /// Add a live line received from a lobby member. The Steam ID must be
        /// the transport-authenticated sender; the name inside the line is only
        /// that sender's claim.
        /// </summary>
        public static ChatMessageRecord AddPlayerLine(ulong senderSteamId, string line)
        {
            ChatMessageRecord record = ChatMessageRecord.FromPeerLine(senderSteamId, line);
            AddRecord(record);
            return record;
        }

        /// <summary>
        /// Show a line on this machine only. It is not kept in the chat history,
        /// which the host sends to players who join later, so a note meant for this
        /// player alone (such as an invite to another game) stays here.
        /// </summary>
        public static void ShowLocalNotice(string message)
        {
            ChatMessageRecord record = ChatMessageRecord.FromLegacy(message);
            CoopMod.Logger.LogInfo($"[ChatManager] Local notice: {record.LegacyText}");
            // The same views AddRecord tells, without the history.
            if (LobbyGUI.Instance != null)
                LobbyGUI.Instance.AddChatMessage(record);
            if (ChatGUI.Instance != null)
                ChatGUI.Instance.AddIncomingMessage(record);
            if (ChatOverlay.Instance != null && record.Kind == ChatMessageKind.System)
                ChatOverlay.Instance.AddSystemMessage(record.Body);
        }

        private static void AddRecord(ChatMessageRecord record)
        {
            // The store drops its oldest line once the limit is exceeded.
            history.Add(record);

            CoopMod.Logger.LogInfo($"[ChatManager] Message added: {record.LegacyText}");

            // Notify lobby chat
            if (LobbyGUI.Instance != null)
            {
                LobbyGUI.Instance.AddChatMessage(record);
            }

            // Notify in-game chat (ChatGUI tab)
            if (ChatGUI.Instance != null)
            {
                ChatGUI.Instance.AddIncomingMessage(record);
            }

            // Player chat already reaches ChatOverlay through LobbyChatSync so
            // it can preserve sender identity and bubbles. System notifications
            // have no separate route; surface those here so sleep/ready/session
            // messages wake the dormant Minecraft-style overlay too.
            if (ChatOverlay.Instance != null &&
                record.Kind == ChatMessageKind.System)
            {
                ChatOverlay.Instance.AddSystemMessage(record.Body);
            }
        }

        /// <summary>
        /// Get all messages for initial sync (e.g., when opening a chat UI)
        /// </summary>
        public static List<string> GetAllMessages()
        {
            return history.ToLegacyStrings(); // Return a copy
        }

        /// <summary>
        /// Get all retained lines with their sender identity, oldest first.
        /// </summary>
        public static IReadOnlyList<ChatMessageRecord> GetAllRecords()
        {
            return history.Snapshot(); // Return a copy
        }

        /// <summary>
        /// Clear all messages (e.g., when leaving a lobby)
        /// </summary>
        public static void ClearMessages()
        {
            history.Clear();
            CoopMod.Logger.LogInfo("[ChatManager] All messages cleared");

            // Notify both UIs to clear their local message lists
            if (LobbyGUI.Instance != null)
            {
                LobbyGUI.Instance.ClearChatMessages();
            }

            if (ChatGUI.Instance != null)
            {
                ChatGUI.Instance.ClearAllMessages();
            }
        }

        /// <summary>
        /// Replace all messages with history from host (used when joining a lobby)
        /// This adds messages WITHOUT broadcasting them back
        /// History comes first, then any local messages added after joining are preserved
        /// </summary>
        public static void SetMessagesFromHistory(List<string> historyMessages)
        {
            // Local messages that were added after we started joining
            // (e.g., "Joined X's lobby!", "Waiting for host...") are kept behind
            // the host history. Replayed host lines carry no sender on the wire
            // and stay unattributed.
            int localCount = history.Count;
            int historyCount = historyMessages != null ? historyMessages.Count : 0;
            history.ReplaceWithHostHistory(historyMessages);
            IReadOnlyList<ChatMessageRecord> allRecords = history.Snapshot();

            CoopMod.Logger.LogInfo($"[ChatManager] Set history: {historyCount} history + {localCount} local = {allRecords.Count} total messages");

            // Update the lobby UI with all messages
            CoopMod.Logger.LogInfo($"[ChatManager] LobbyGUI.Instance: {(LobbyGUI.Instance != null ? "exists" : "null")}");
            if (LobbyGUI.Instance != null)
            {
                CoopMod.Logger.LogInfo($"[ChatManager] LobbyGUI.activeSelf: {LobbyGUI.Instance.gameObject.activeSelf}");
                LobbyGUI.Instance.ClearChatMessages();
                for (int i = 0; i < allRecords.Count; i++)
                {
                    CoopMod.Logger.LogInfo($"[ChatManager] Adding message to UI: {allRecords[i].LegacyText}");
                    LobbyGUI.Instance.AddChatMessage(allRecords[i]);
                }
                CoopMod.Logger.LogInfo($"[ChatManager] Finished adding {allRecords.Count} messages to UI");
            }
            else
            {
                CoopMod.Logger.LogWarning("[ChatManager] LobbyGUI.Instance is null when setting history!");
            }
        }

        /// <summary>
        /// Get the last N messages (for in-game chat which shows fewer messages)
        /// </summary>
        public static List<string> GetLastMessages(int count)
        {
            return history.LastLegacyStrings(count);
        }
    }
}
