using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using BepInEx.Logging;
using Steamworks;
using UnityEngine;

namespace GraveyardKeeperCoop.Network
{
    /// <summary>
    /// Copies each client's own log lines into the host's log, so the host's
    /// LogOutput.log holds the whole session in one file (user decision 2026-12-06:
    /// always on, in every build, with no setting to turn it off).
    ///
    /// Every player records the lines its own BepInEx log file gets. A client that
    /// is connected to a host sends them in small batches on the ordinary reliable
    /// lane: at most one batch every half second, a quarter second after an error,
    /// and never more than <see cref="MaxBatchPayloadBytes"/> of text in one frame.
    /// Its first batches after it connects carry its startup lines and what it
    /// logged before joining. The host writes each line into its own log file with
    /// the sender's nametag in front, through BepInEx's own buffered writer, so the
    /// cost on either side is close to that of writing the line locally.
    ///
    /// The host never trusts the text: every physical line of it gets the tag, so a
    /// client cannot write a line that looks like the host's, the tag comes from
    /// the host's own Steam view of the authenticated sender, control characters
    /// are replaced, and each sender's total is capped per lobby.
    /// </summary>
    internal static class ClientLogRelay
    {
        internal const byte FrameVersion = 1;

        /// <summary>The first batch this client sends to this host in this session.</summary>
        internal const byte FlagStreamStart = 1;

        /// <summary>The batch that holds the last line logged before the client connected.</summary>
        internal const byte FlagBacklogEnd = 2;

        internal const byte KnownFlags = FlagStreamStart | FlagBacklogEnd;

        /// <summary>Largest UTF-8 size of one log entry on the wire; longer entries are cut.</summary>
        internal const int MaxEntryUtf8Bytes = 7 * 1024;

        /// <summary>Most entry text in one frame. A single entry may use all of it.</summary>
        internal const int MaxBatchPayloadBytes = 8 * 1024;

        internal const int MaxEntriesPerBatch = 256;

        /// <summary>
        /// Largest whole frame: opcode, version, flags, dropped count, entry count,
        /// and the entries with their two-byte length prefixes.
        /// </summary>
        internal const int MaxFrameBytes = 1 + 1 + 1 + 4 + 2 + MaxBatchPayloadBytes + (MaxEntriesPerBatch * 2);

        private const float SendIntervalSeconds = 0.5f;
        private const float UrgentIntervalSeconds = 0.25f;

        // A client's memory for lines not sent yet, and how much of what it logged
        // before joining a host it sends (the most recent part).
        private const int MaxBufferedChars = 2 * 1024 * 1024;
        private const int MaxBufferedEntries = 40000;
        private const int MaxBacklogChars = 512 * 1024;

        // The startup lines (BepInEx, Unity, loaded plugins, the mod's own start)
        // are kept apart and sent at the start of every connection.
        private const int MaxHeaderEntries = 150;
        private const int MaxSeededFileBytes = 64 * 1024;

        // What the host writes for one sender in one lobby before it stops.
        private const long MaxRelayedCharsPerSender = 32L * 1024 * 1024;
        private const int MaxTagChars = 32;

        private static readonly object gate = new object();

        // ---- Capture (any thread, under gate) ----
        private static readonly List<string> header = new List<string>();
        private static readonly Queue<string> pending = new Queue<string>();
        private static int pendingChars;
        private static int pendingBacklog;
        private static uint dropped;
        private static bool errorPending;
        private static bool headerOpen = true;
        private static LogLevel captureLevels =
            LogLevel.Fatal | LogLevel.Error | LogLevel.Warning | LogLevel.Message | LogLevel.Info;
        private static bool captureUnityLog;
        private static CaptureListener listener;

        // Set while this game hosts: its lines are already in its own file, so
        // nothing is recorded for sending.
        private static volatile bool hosting;

        // ---- Client stream (main thread) ----
        private static bool streamOpen;
        private static ulong streamHost;
        private static ulong streamLobby;
        private static ulong streamNonce;
        private static bool streamStartSent;
        private static bool backlogEndSent;
        private static int headerCursor;
        private static List<string> retryEntries;
        private static int retryHeaderEntries;
        private static byte[] retryFrame;
        private static bool retryEndsBacklog;
        private static float lastSentAt = float.NegativeInfinity;
        private static bool headerClosed;

        // ---- Host (main thread) ----
        private static TextWriter hostWriter;
        private static bool hostWriterResolved;
        private static ulong hostLobby;
        private static readonly Dictionary<ulong, long> relayedChars = new Dictionary<ulong, long>();
        // Only names Steam has resolved are kept; a fallback tag is asked for again.
        private static readonly Dictionary<ulong, string> tags = new Dictionary<ulong, string>();

        /// <summary>
        /// Starts recording this game's log lines. Called first in the plugin's
        /// Awake, so the mod's own start is recorded; the BepInEx and plugin lines
        /// written before it are read once from the log file.
        /// </summary>
        internal static void InstallCapture()
        {
            if (listener != null)
                return;

            try
            {
                DiskLogListener disk = FindDiskListener();
                if (disk != null)
                {
                    captureLevels = disk.DisplayedLogLevel;
                    captureUnityLog = disk.WriteFromUnityLog;
                    SeedHeaderFromLogFile(disk);
                }

                listener = new CaptureListener();
                BepInEx.Logging.Logger.Listeners.Add(listener);
            }
            catch (Exception)
            {
                // A failed install only means this game's lines are not relayed. It
                // must not log: a log line here would come back through the listener.
            }
        }

        private static DiskLogListener FindDiskListener()
        {
            foreach (ILogListener candidate in BepInEx.Logging.Logger.Listeners)
            {
                if (candidate is DiskLogListener disk && disk.LogWriter != null)
                    return disk;
            }
            return null;
        }

        /// <summary>
        /// Reads the lines BepInEx wrote before the mod loaded (its version, Unity's,
        /// the plugin list) from this game's own log file. The file is found through
        /// BepInEx's writer, so a second game sharing the folder never reads the
        /// other's file. Any failure leaves the header to the captured lines.
        /// </summary>
        private static void SeedHeaderFromLogFile(DiskLogListener disk)
        {
            string path = TryGetLogFilePath(disk.LogWriter);
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
                return;

            disk.LogWriter.Flush();
            string text;
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                       FileShare.ReadWrite | FileShare.Delete))
            {
                long start = Math.Max(0L, stream.Length - MaxSeededFileBytes);
                stream.Position = start;
                var bytes = new byte[(int)(stream.Length - start)];
                int read = 0;
                while (read < bytes.Length)
                {
                    int got = stream.Read(bytes, read, bytes.Length - read);
                    if (got <= 0)
                        break;
                    read += got;
                }
                text = Encoding.UTF8.GetString(bytes, 0, read);
            }

            string[] lines = text.Split('\n');
            lock (gate)
            {
                foreach (string raw in lines)
                {
                    string line = raw.TrimEnd('\r');
                    if (line.Length == 0)
                        continue;
                    if (header.Count >= MaxHeaderEntries)
                        break;
                    header.Add(CutEntry(line));
                }
            }
        }

        /// <summary>
        /// The file behind BepInEx's synchronized writer: the synchronized wrapper's
        /// inner writer, its stream, the stream's name. Null when any step differs
        /// on this runtime.
        /// </summary>
        private static string TryGetLogFilePath(TextWriter writer)
        {
            try
            {
                TextWriter inner = writer as StreamWriter;
                if (inner == null && writer != null)
                {
                    FieldInfo field = writer.GetType().GetField("_out",
                        BindingFlags.Instance | BindingFlags.NonPublic);
                    inner = field?.GetValue(writer) as TextWriter;
                }
                return ((inner as StreamWriter)?.BaseStream as FileStream)?.Name;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private sealed class CaptureListener : ILogListener
        {
            public void LogEvent(object sender, LogEventArgs eventArgs)
            {
                if (hosting || eventArgs == null || (eventArgs.Level & captureLevels) == 0)
                    return;
                if (!captureUnityLog && eventArgs.Source is UnityLogSource)
                    return;

                string line;
                try { line = eventArgs.ToString(); }
                catch (Exception) { return; }
                Capture(line, (eventArgs.Level & (LogLevel.Error | LogLevel.Fatal)) != 0);
            }

            public void Dispose() { }
        }

        private static void Capture(string line, bool urgent)
        {
            if (line == null)
                return;
            line = CutEntry(line);
            lock (gate)
            {
                if (headerOpen && header.Count < MaxHeaderEntries)
                {
                    header.Add(line);
                    if (header.Count >= MaxHeaderEntries)
                        headerOpen = false;
                    return;
                }
                headerOpen = false;
                pending.Enqueue(line);
                pendingChars += line.Length;
                while (pending.Count > 0 &&
                       (pendingChars > MaxBufferedChars || pending.Count > MaxBufferedEntries))
                    DropOldestPending();
                if (urgent)
                    errorPending = true;
            }
        }

        // Under gate.
        private static void DropOldestPending()
        {
            pendingChars -= pending.Dequeue().Length;
            if (pendingBacklog > 0)
                pendingBacklog--;
            if (dropped < uint.MaxValue)
                dropped++;
        }

        /// <summary>
        /// Ends the startup header: lines after this are ordinary lines. The first
        /// network tick calls it, so the header is the game's and the mod's start
        /// and not the first minutes of play.
        /// </summary>
        private static void CloseHeader()
        {
            lock (gate)
                headerOpen = false;
        }

        /// <summary>A long entry is cut, by characters here and to the byte limit when sent.</summary>
        private static string CutEntry(string line)
        {
            const string marker = " ...[cut]";
            int keep = MaxEntryUtf8Bytes - marker.Length;
            if (line.Length <= keep)
                return line;
            return SafeSubstring(line, keep) + marker;
        }

        private static string SafeSubstring(string text, int length)
        {
            if (length <= 0)
                return string.Empty;
            if (length >= text.Length)
                return text;
            if (char.IsHighSurrogate(text[length - 1]))
                length--;
            return text.Substring(0, length);
        }

        /// <summary>Cuts an entry until its UTF-8 form fits on the wire.</summary>
        private static string FitUtf8(string entry)
        {
            if (Encoding.UTF8.GetByteCount(entry) <= MaxEntryUtf8Bytes)
                return entry;
            // At most three bytes per UTF-16 unit, four per surrogate pair.
            string cut = SafeSubstring(entry, MaxEntryUtf8Bytes / 3 - 16) + " ...[cut]";
            return Encoding.UTF8.GetByteCount(cut) <= MaxEntryUtf8Bytes ? cut : string.Empty;
        }

        // ================================================================
        // Client
        // ================================================================

        /// <summary>
        /// Main-thread tick. A client connected to a host sends what it has; a host
        /// records nothing, since its lines are already in its own file.
        /// </summary>
        internal static void Tick(SteamP2PManager p2p)
        {
            if (!headerClosed)
            {
                headerClosed = true;
                CloseHeader();
            }
            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            if (lobby != null && lobby.IsInLobby && lobby.IsHost)
            {
                EndStream();
                if (!hosting)
                {
                    hosting = true;
                    DiscardWhileHosting();
                }
                return;
            }
            hosting = false;
            if (lobby == null || !lobby.IsInLobby || p2p == null)
            {
                EndStream();
                return;
            }

            float now = Time.realtimeSinceStartup;
            bool urgent;
            lock (gate)
                urgent = errorPending;
            float wait = urgent ? UrgentIntervalSeconds : SendIntervalSeconds;
            if (now - lastSentAt < wait)
                return;
            if (!HasAnythingToSend())
                return;
            // One attempt per interval, whatever its outcome, so a client still
            // waiting for its host connection does not ask Steam every frame.
            lastSentAt = now;

            if (!p2p.TryGetLogRelayHost(out CSteamID host, out ulong lobbyId, out ulong nonce))
            {
                EndStream();
                return;
            }
            if (!streamOpen || streamHost != host.m_SteamID || streamLobby != lobbyId ||
                streamNonce != nonce)
                BeginStream(host.m_SteamID, lobbyId, nonce);

            if (retryFrame == null && !TryBuildBatch())
                return;
            if (!p2p.SendClientLogBatch(retryFrame))
                return;

            if (retryEndsBacklog)
                backlogEndSent = true;
            streamStartSent = true;
            retryFrame = null;
            retryEntries = null;
            retryHeaderEntries = 0;
            retryEndsBacklog = false;
        }

        private static bool HasAnythingToSend()
        {
            if (retryFrame != null)
                return true;
            lock (gate)
            {
                if (pending.Count > 0 || dropped > 0)
                    return true;
                return !streamOpen || headerCursor < header.Count;
            }
        }

        private static void BeginStream(ulong host, ulong lobbyId, ulong nonce)
        {
            EndStream();
            streamOpen = true;
            streamHost = host;
            streamLobby = lobbyId;
            streamNonce = nonce;
            streamStartSent = false;
            backlogEndSent = false;
            headerCursor = 0;
            lock (gate)
            {
                // What was logged before this connection is sent first, the most
                // recent part of it; the rest counts as not sent.
                while (pendingChars > MaxBacklogChars && pending.Count > 0)
                    DropOldestPending();
                pendingBacklog = pending.Count;
            }
        }

        /// <summary>
        /// Closes the current stream. A batch that never left is put back in front
        /// of the waiting lines, except its startup lines, which the next stream
        /// sends again from the start.
        /// </summary>
        private static void EndStream()
        {
            if (!streamOpen)
                return;
            streamOpen = false;
            streamHost = 0UL;
            streamLobby = 0UL;
            streamNonce = 0UL;
            List<string> unsent = retryEntries;
            int skip = retryHeaderEntries;
            retryFrame = null;
            retryEntries = null;
            retryHeaderEntries = 0;
            retryEndsBacklog = false;
            if (unsent == null || unsent.Count <= skip)
                return;
            lock (gate)
            {
                var rebuilt = new Queue<string>(unsent.Count - skip + pending.Count);
                for (int i = skip; i < unsent.Count; i++)
                {
                    rebuilt.Enqueue(unsent[i]);
                    pendingChars += unsent[i].Length;
                }
                while (pending.Count > 0)
                    rebuilt.Enqueue(pending.Dequeue());
                while (rebuilt.Count > 0)
                    pending.Enqueue(rebuilt.Dequeue());
                while (pending.Count > 0 &&
                       (pendingChars > MaxBufferedChars || pending.Count > MaxBufferedEntries))
                    DropOldestPending();
            }
        }

        private static void DiscardWhileHosting()
        {
            lock (gate)
            {
                pending.Clear();
                pendingChars = 0;
                pendingBacklog = 0;
                dropped = 0;
                errorPending = false;
            }
        }

        /// <summary>
        /// Takes the next batch: the startup lines first, then the waiting lines in
        /// order, up to the frame's limits. The frame is kept until it was sent.
        /// </summary>
        private static bool TryBuildBatch()
        {
            var entries = new List<string>();
            int bytes = 0;
            int fromHeader = 0;
            uint droppedNow;
            bool endsBacklog;
            lock (gate)
            {
                while (headerCursor < header.Count && entries.Count < MaxEntriesPerBatch)
                {
                    string entry = FitUtf8(header[headerCursor]);
                    int size = Encoding.UTF8.GetByteCount(entry);
                    if (entries.Count > 0 && bytes + size > MaxBatchPayloadBytes)
                        break;
                    entries.Add(entry);
                    bytes += size;
                    headerCursor++;
                    fromHeader++;
                }
                while (headerCursor >= header.Count && pending.Count > 0 &&
                       entries.Count < MaxEntriesPerBatch)
                {
                    string entry = FitUtf8(pending.Peek());
                    int size = Encoding.UTF8.GetByteCount(entry);
                    if (entries.Count > 0 && bytes + size > MaxBatchPayloadBytes)
                        break;
                    pendingChars -= pending.Dequeue().Length;
                    if (pendingBacklog > 0)
                        pendingBacklog--;
                    entries.Add(entry);
                    bytes += size;
                }
                droppedNow = dropped;
                dropped = 0;
                if (pending.Count == 0)
                    errorPending = false;
                endsBacklog = !backlogEndSent && headerCursor >= header.Count && pendingBacklog == 0;
            }

            if (entries.Count == 0 && droppedNow == 0 && streamStartSent && !endsBacklog)
                return false;

            byte flags = 0;
            if (!streamStartSent)
                flags |= FlagStreamStart;
            if (endsBacklog)
                flags |= FlagBacklogEnd;

            byte[] frame = WriteFrame(flags, droppedNow, entries);
            if (frame == null)
                return false;
            retryFrame = frame;
            retryEntries = entries;
            retryHeaderEntries = fromHeader;
            retryEndsBacklog = endsBacklog;
            return true;
        }

        internal static byte[] WriteFrame(byte flags, uint droppedCount, List<string> entries)
        {
            if ((flags & ~KnownFlags) != 0 || entries == null || entries.Count > MaxEntriesPerBatch)
                return null;
            using (var writer = new MsgWriter(Op.ClientLogRelay, 512))
            {
                writer.Write(FrameVersion);
                writer.Write(flags);
                writer.Write(droppedCount);
                writer.Write((ushort)entries.Count);
                foreach (string entry in entries)
                    writer.Write(entry ?? string.Empty);
                byte[] frame = writer.ToArray();
                return frame.Length <= MaxFrameBytes ? frame : null;
            }
        }

        // ================================================================
        // Host
        // ================================================================

        /// <summary>
        /// Reads one batch, refusing anything outside the frame's limits. The
        /// reader is past the opcode.
        /// </summary>
        internal static bool TryReadFrame(ref MsgReader reader, out byte flags, out uint droppedCount,
            out List<string> entries)
        {
            flags = 0;
            droppedCount = 0;
            entries = null;
            if (reader.Length > MaxFrameBytes || reader.Remaining < 1 + 1 + 4 + 2)
                return false;
            if (reader.ReadByte() != FrameVersion)
                return false;
            flags = reader.ReadByte();
            if ((flags & ~KnownFlags) != 0)
                return false;
            droppedCount = reader.ReadUInt32();
            int count = reader.ReadUInt16();
            if (count > MaxEntriesPerBatch)
                return false;
            var read = new List<string>(count);
            int total = 0;
            for (int i = 0; i < count; i++)
            {
                if (!reader.TryReadString(MaxEntryUtf8Bytes, out string entry))
                    return false;
                total += entry.Length;
                if (total > MaxBatchPayloadBytes)
                    return false;
                read.Add(entry);
            }
            if (reader.Remaining != 0)
                return false;
            entries = read;
            return true;
        }

        /// <summary>
        /// Writes one client batch into the host's own log file, every line behind
        /// the sender's nametag. Main thread; one write call keeps the batch
        /// together between the host's own lines.
        /// </summary>
        internal static void WriteRelayedBatch(CSteamID sender, ulong lobbyId, byte flags,
            uint droppedCount, List<string> entries)
        {
            TextWriter writer = ResolveHostWriter();
            if (writer == null || sender == CSteamID.Nil)
                return;

            if (hostLobby != lobbyId)
            {
                hostLobby = lobbyId;
                relayedChars.Clear();
                tags.Clear();
            }

            ulong id = sender.m_SteamID;
            relayedChars.TryGetValue(id, out long used);
            if (used >= MaxRelayedCharsPerSender)
                return;

            if ((flags & FlagStreamStart) != 0 || !tags.TryGetValue(id, out string tag))
            {
                tag = MakeTag(sender, out bool resolved);
                if (resolved)
                    tags[id] = tag;
                else
                    tags.Remove(id);
            }

            var text = new StringBuilder(256);
            if ((flags & FlagStreamStart) != 0)
                AppendLine(text, tag, "---- this player's log; its lines from before joining come first ----");
            if (droppedCount > 0)
                AppendLine(text, tag, "---- " + droppedCount + " earlier lines were not sent ----");
            foreach (string entry in entries)
            {
                string[] lines = entry.Split('\n');
                int count = lines.Length;
                // An entry that ends with a line break has no last line.
                if (count > 1 && lines[count - 1].Length == 0)
                    count--;
                for (int i = 0; i < count; i++)
                    AppendLine(text, tag, Clean(lines[i]));
            }
            if ((flags & FlagBacklogEnd) != 0)
                AppendLine(text, tag, "---- caught up with this player's earlier lines ----");

            used += text.Length;
            if (used >= MaxRelayedCharsPerSender)
                AppendLine(text, tag, "---- limit reached; this player's further lines are not written ----");
            relayedChars[id] = used;

            try { writer.Write(text.ToString()); }
            catch (Exception) { }
        }

        private static void AppendLine(StringBuilder text, string tag, string line)
        {
            text.Append(tag).Append(' ').Append(line).Append(Environment.NewLine);
        }

        private static TextWriter ResolveHostWriter()
        {
            if (hostWriterResolved)
                return hostWriter;
            hostWriterResolved = true;
            try { hostWriter = FindDiskListener()?.LogWriter; }
            catch (Exception) { hostWriter = null; }
            return hostWriter;
        }

        /// <summary>
        /// The sender's nametag: its Steam name as this host sees it, made safe for
        /// one line, with the in-game nametag's fallback while Steam does not know
        /// the name yet.
        /// </summary>
        private static string MakeTag(CSteamID sender, out bool resolved)
        {
            string name = null;
            try
            {
                if (SteamManager.Initialized)
                    name = SteamFriends.GetFriendPersonaName(sender);
            }
            catch (Exception) { }
            if (name == "[unknown]")
                name = null;

            var clean = new StringBuilder(MaxTagChars);
            if (!string.IsNullOrEmpty(name))
            {
                foreach (char c in name)
                {
                    if (clean.Length >= MaxTagChars)
                        break;
                    if (char.IsControl(c) || c == '\u2028' || c == '\u2029')
                        continue;
                    clean.Append(c == '[' ? '(' : c == ']' ? ')' : c);
                }
            }
            string trimmed = clean.ToString().Trim();
            resolved = trimmed.Length > 0;
            if (!resolved)
                trimmed = "Player_" + (sender.m_SteamID % 10000UL);
            return "[" + trimmed + "]";
        }

        /// <summary>One relayed line: no carriage return, no other control character.</summary>
        private static string Clean(string line)
        {
            StringBuilder clean = null;
            for (int i = 0; i < line.Length; i++)
            {
                char c = line[i];
                bool bad = (c < ' ' && c != '\t') || c == '\u007f' || c == '\u0085' ||
                           c == '\u2028' || c == '\u2029';
                if (!bad)
                {
                    clean?.Append(c);
                    continue;
                }
                if (clean == null)
                {
                    clean = new StringBuilder(line.Length);
                    clean.Append(line, 0, i);
                }
                if (c != '\r')
                    clean.Append('?');
            }
            return clean == null ? line : clean.ToString();
        }
    }
}
