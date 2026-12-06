using System.Collections.Generic;
using UnityEngine;
using ChatMessageKind = GraveyardKeeperCoop.Utils.ChatMessageKind;
using ChatMessageRecord = GraveyardKeeperCoop.Utils.ChatMessageRecord;
using PlayerIdentificationColors = GraveyardKeeperCoop.Multiplayer.PlayerIdentificationColors;
using PlayerIdentificationRgb = GraveyardKeeperCoop.Multiplayer.PlayerIdentificationRgb;

namespace GraveyardKeeperCoop.UI
{
    /// <summary>
    /// SIMPLE chat panel for in-game GameGUI - just a label, no bullshit
    /// </summary>
    public class InGameChatPanel : MonoBehaviour
    {
        private UILabel chatLabel;
        private GameObject chatBackground;
        // Records, not strings: each line keeps the sender it was stored with.
        private List<ChatMessageRecord> chatMessages = new List<ChatMessageRecord>();
        // The sender's outline tone at the moment each record was added (null
        // when it had none), kept in step with chatMessages: existing lines
        // keep the presentation they were written with.
        private List<string> chatOutlines = new List<string>();
        // Draws the label through the sender-only outline mask shared with the
        // in-game overlay.
        private ChatHistoryRenderer historyRenderer;
        private readonly List<ChatHistoryEntry> visibleEntries = new List<ChatHistoryEntry>();
        private const int MAX_CHAT_MESSAGES = 50;
        private const int CHAT_WIDTH = 280;
        private const int MAX_VISIBLE_LINES = 17;
        private int scrollOffset = 0; // How many messages to scroll back
        private bool reachedFirstMessage = false; // Track if we've reached the start of chat history

        public void Initialize(Transform parent, Vector3 localPosition, UIFont font, Color textColor, GameObject backgroundTemplate)
        {
            transform.SetParent(parent, false);
            gameObject.name = "InGameChatPanel";
            gameObject.layer = 13;
            transform.localPosition = localPosition;
            
            // Create background at the SAME position as this panel
            chatBackground = Object.Instantiate(backgroundTemplate, parent);
            chatBackground.name = "InGameChatBackground";
            chatBackground.layer = 13;
            chatBackground.transform.localPosition = localPosition; // SAME position as panel
            chatBackground.transform.localScale = Vector3.one;
            
            // Clean up the background
            var saveSlotGUI = chatBackground.GetComponent<SaveSlotGUI>();
            if (saveSlotGUI != null) Object.Destroy(saveSlotGUI);
            
            var colliders = chatBackground.GetComponentsInChildren<Collider>(true);
            foreach (var col in colliders) Object.Destroy(col);
            
            var labels = chatBackground.GetComponentsInChildren<UILabel>(true);
            foreach (var label in labels) Object.Destroy(label.gameObject);
            
            var buttons = chatBackground.GetComponentsInChildren<UIButton>(true);
            foreach (var button in buttons) Object.Destroy(button.gameObject);
            
            // Resize background for chat area
            var bgWidget = chatBackground.GetComponent<UIWidget>();
            if (bgWidget != null)
            {
                bgWidget.width = 300;
                bgWidget.height = 325;
                bgWidget.pivot = UIWidget.Pivot.TopLeft; // Top-left so height extends downward
            }
            
            // Move background slightly to the left so text appears inside
            chatBackground.transform.localPosition = new Vector3(localPosition.x - 60, localPosition.y + 10, localPosition.z);
            
            chatLabel = gameObject.AddComponent<UILabel>();
            chatLabel.bitmapFont = font;
            chatLabel.text = "";
            chatLabel.fontSize = 18;
            chatLabel.color = Color.white;
            chatLabel.alignment = NGUIText.Alignment.Left;
            chatLabel.pivot = UIWidget.Pivot.TopLeft;
            chatLabel.overflowMethod = UILabel.Overflow.ResizeHeight;
            chatLabel.width = CHAT_WIDTH;
            chatLabel.depth = 106;
            chatLabel.supportEncoding = true;
            chatLabel.maxLineCount = 0;
            chatLabel.multiLine = true;

            // The mask is a disabled companion beside the label. Only the
            // messages that fit are ever handed to the renderer, so it needs
            // no off-viewport culling of its own.
            var maskGO = NGUITools.AddChild(gameObject);
            maskGO.name = "ChatSenderOutlineMask";
            historyRenderer = new ChatHistoryRenderer(
                chatLabel, maskGO.AddComponent<UILabel>(), float.MinValue, float.MaxValue);
            
            // Position text to start inside the background (offset down from top)
            transform.localPosition = new Vector3(localPosition.x - 50, localPosition.y, localPosition.z);
            
            CoopMod.Logger.LogInfo($"InGameChatPanel initialized at {localPosition}");
        }

        private void Update()
        {
            long __hotSection = GraveyardKeeperCoop.Utils.FrameProfiler.BeginSection();
            try
            {
                // Handle scroll wheel input
                float scroll = Input.GetAxis("Mouse ScrollWheel");
                if (scroll != 0f)
                {
                    int oldOffset = scrollOffset;
                    
                    if (scroll > 0) // Scroll up = go back in history
                    {
                        // Only allow scrolling up if we haven't reached the first message yet
                        if (!reachedFirstMessage)
                        {
                            scrollOffset++;
                        }
                    }
                    else // Scroll down = go forward to recent
                    {
                        scrollOffset--;
                        scrollOffset = Mathf.Max(0, scrollOffset); // Can't go below 0
                    }
                    
                    // Only update display if scroll offset actually changed
                    if (oldOffset != scrollOffset)
                    {
                        UpdateDisplay();
                    }
                }
            
            }
            finally { GraveyardKeeperCoop.Utils.FrameProfiler.EndSection("Hot.InGameChatPanel", __hotSection); }
        }

        public void AddMessage(string message)
        {
            // Text-only callers carry no sender; the line stays unattributed.
            AddMessage(ChatMessageRecord.FromLegacy(message));
        }

        public void AddMessage(ChatMessageRecord record)
        {
            if (record == null)
                return;

            string message = record.LegacyText;
            chatMessages.Add(record);
            chatOutlines.Add(SnapshotOutline(record));
            
            if (chatMessages.Count > MAX_CHAT_MESSAGES)
            {
                chatMessages.RemoveAt(0);
                chatOutlines.RemoveAt(0);
            }
            
            // Reset scroll to bottom when new message arrives
            scrollOffset = 0;
            
            CoopMod.Logger.LogInfo($"[InGameChatPanel] AddMessage called: '{message}', total messages: {chatMessages.Count}");
            
            UpdateDisplay();
        }

        public int GetMessageCount()
        {
            return chatMessages.Count;
        }

        public void ClearAllMessages()
        {
            chatMessages.Clear();
            chatOutlines.Clear();
            scrollOffset = 0;
            UpdateDisplay();
            CoopMod.Logger.LogInfo("[InGameChatPanel] All messages cleared");
        }

        private void UpdateDisplay()
        {
            if (chatLabel == null || historyRenderer == null)
            {
                CoopMod.Logger.LogWarning("[InGameChatPanel] UpdateDisplay called but chatLabel is null!");
                return;
            }

            int totalMessages = chatMessages.Count;
            
            CoopMod.Logger.LogInfo($"[InGameChatPanel] UpdateDisplay: {totalMessages} messages, scrollOffset: {scrollOffset}");
            
            visibleEntries.Clear();
            if (totalMessages == 0)
            {
                historyRenderer.SetEntries(visibleEntries);
                return;
            }
            
            // Build entries from bottom up, counting lines as we go
            int lineCount = 0;
            int messagesIncluded = 0;
            reachedFirstMessage = false; // Reset flag
            
            // Start from the most recent message and work backwards
            for (int i = totalMessages - 1 - scrollOffset; i >= 0; i--)
            {
                // Format the message with NGUI color codes. ChatRecordMarkup
                // colours a player line from its record and keeps the legacy
                // markup for system and unattributed lines.
                ChatHistoryEntry entry = ChatRecordMarkup.InGameEntry(chatMessages[i], chatOutlines[i]);
                string formattedMsg = entry.Text;
                
                // Calculate how many lines this message will take
                // Approximate: count characters and divide by width (~40 chars per line for 280 width)
                int messageLines = CalculateLineCount(formattedMsg);
                
                // Check if adding this message would exceed the line limit
                if (lineCount + messageLines > MAX_VISIBLE_LINES)
                {
                    break; // Stop adding messages
                }
                
                // Add this message to the top of our entries
                visibleEntries.Insert(0, entry);
                lineCount += messageLines;
                messagesIncluded++;
                
                // Check if we've reached the first message
                if (i == 0)
                {
                    reachedFirstMessage = true;
                }
            }

            // The renderer joins the entries with newlines exactly as the single
            // label did, and writes the matching sender-only mask.
            historyRenderer.SetEntries(visibleEntries);
        }

        /// <summary>
        /// The outline tone comes from the Steam ID retained with the record,
        /// never from the name shown in the line: two players may share a name.
        /// </summary>
        private static string SnapshotOutline(ChatMessageRecord record)
        {
            return record.Kind == ChatMessageKind.Player &&
                PlayerIdentificationColors.TryGetOutlineRgb(
                    record.SenderSteamId, out PlayerIdentificationRgb outline)
                ? outline.ToHexRgb()
                : null;
        }
        
        private bool wrapReady;

        private int CalculateLineCount(string message)
        {
            // The rows the label itself will wrap this message into. The estimate
            // below counted too many rows for ordinary words, so the tab stopped
            // well before the panel was full (live 12-06); it stays the fallback.
            try
            {
                if (chatLabel != null)
                {
                    if (!wrapReady)
                    {
                        // Wrap reads the label's processed font size.
                        chatLabel.ProcessText();
                        wrapReady = true;
                    }
                    if (chatLabel.Wrap(message ?? string.Empty, out string wrapped) && wrapped != null)
                    {
                        int rows = 1;
                        for (int c = 0; c < wrapped.Length; c++)
                            if (wrapped[c] == '\n') rows++;
                        return rows;
                    }
                }
            }
            catch (System.Exception)
            {
                // Fall through to the estimate.
            }

            // Remove NGUI color codes for accurate character counting
            string cleanText = System.Text.RegularExpressions.Regex.Replace(message, @"\[[-/]?\w*\]", "");
            
            // Keep this conservative so NGUI wrapping cannot add hidden extra rows
            // that reach the input field.
            int charsPerLine = 34;
            
            int length = cleanText.Length;
            if (length == 0) return 1;
            
            // Calculate number of lines needed
            int lines = (length + charsPerLine - 1) / charsPerLine; // Ceiling division
            return Mathf.Max(1, lines);
        }

        public void ClearMessages()
        {
            chatMessages.Clear();
            chatOutlines.Clear();
            if (chatLabel != null && historyRenderer != null)
            {
                visibleEntries.Clear();
                historyRenderer.SetEntries(visibleEntries);
            }
        }
    }
}
