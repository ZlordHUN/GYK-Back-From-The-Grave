using System;
using System.Text;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Which legacy technology text exchange a payload is. The technology lane
    /// carries a binary snapshot and seven text prefixes on one opcode, and
    /// only the prefix tells them apart. Zero is the value a forgotten
    /// assignment produces and is refused everywhere.
    /// </summary>
    internal enum TechLegacyEventKind : byte
    {
        /// <summary>No kind recorded, or the payload matched no prefix. Refused.</summary>
        None = 0,

        /// <summary>A member tells the host which fishing recipe its own catch unlocked.</summary>
        FishingRecipe = 1,

        /// <summary>A peer reports that its native code unlocked a craft.</summary>
        CraftUnlock = 2,

        /// <summary>A peer reports that its native code unlocked a technology.</summary>
        TechUnlock = 3,

        /// <summary>A peer reports that its native code revealed a hidden technology.</summary>
        TechReveal = 4,

        /// <summary>A peer opened a forced technology popup and asks the others to show it.</summary>
        TechPresentation = 5,

        /// <summary>A peer opened a tutorial window and asks the others to show it.</summary>
        TutorialPresentation = 6,

        /// <summary>A peer closed a shared popup first and lets the popup's owner continue.</summary>
        PresentationAdvance = 7
    }

    /// <summary>
    /// What a legacy text event proves about who is acting. This is the reason
    /// each exchange needs a replacement: most of them prove only that some
    /// remote peer sent the bytes.
    /// </summary>
    internal enum TechLegacyIdentity : byte
    {
        /// <summary>No answer recorded. Refused.</summary>
        None = 0,

        /// <summary>The receiver knows only that the sender is a remote peer; the body names content, not a session or an actor.</summary>
        SenderOnly = 1,

        /// <summary>As SenderOnly, and the body names a kind of popup rather than the popup being acknowledged.</summary>
        KindOnly = 2,

        /// <summary>The body carries the lobby, host, epoch and acting player, and the receiver holds each equal to its own session.</summary>
        SessionAndActor = 3,

        /// <summary>
        /// As SenderOnly, and the body names one popup by its popup ID
        /// (TechPresentationPopupId). A receiver matches an acknowledgement to
        /// the popup it has open, or takes the ID a frame carries for the
        /// popup it opens. The ID is not authenticated beyond the sender.
        /// </summary>
        PopupId = 4
    }

    /// <summary>
    /// What a peer does when it receives a legacy text event. Recorded for the
    /// host and for a member separately because the same bytes mean a native
    /// mutation on one and a hint on the other.
    /// </summary>
    internal enum TechLegacyReceiptEffect : byte
    {
        /// <summary>No answer recorded. Refused.</summary>
        None = 0,

        /// <summary>Runs native <c>GameSave.UnlockCraft</c> for the named craft.</summary>
        NativeUnlockCraft = 1,

        /// <summary>Runs native <c>GameSave.UnlockTech</c>, which also applies the technology's perks and script.</summary>
        NativeUnlockTechAndApply = 2,

        /// <summary>Runs native <c>GameSave.RevealHiddenTech</c> for a known hidden technology.</summary>
        NativeReveal = 3,

        /// <summary>Remembers the id so a popup can be shown once a host snapshot confirms it; no native mutation.</summary>
        SnapshotConfirmedPopupHint = 4,

        /// <summary>Opens the technology dialog as a callback-free pseudo-technology; no native mutation.</summary>
        PseudoPopup = 5,

        /// <summary>Opens the tutorial window without a callback; no native mutation.</summary>
        TutorialWindow = 6,

        /// <summary>Runs the local popup owner's pending callback, which commits its unlock or reveal.</summary>
        InvokeOwnerCallbackAndCommit = 7,

        /// <summary>Checks the session, actor and recipe derivation, then records the recipe on the host.</summary>
        HostRecipeIntent = 8,

        /// <summary>
        /// The receiver discards the event without acting. Distinct from None
        /// so that "this role ignores it" is a recorded answer and not an
        /// unfilled column.
        /// </summary>
        Discarded = 9
    }

    /// <summary>Which peers produce a legacy text event today.</summary>
    internal enum TechLegacySender : byte
    {
        /// <summary>No answer recorded. Refused.</summary>
        None = 0,

        /// <summary>Whichever peer's native code ran: the host or any member.</summary>
        AnyPeer = 1,

        /// <summary>Only a member; the host applies its own case locally and sends nothing.</summary>
        MemberOnly = 2,

        /// <summary>Only the host announces it; a receiver takes it from the host alone and refuses any other peer.</summary>
        HostOnly = 3
    }

    /// <summary>
    /// Whether a receiver validates more than "a remote peer sent this" before
    /// acting on a legacy text event.
    /// </summary>
    internal enum TechLegacyLaneStatus : byte
    {
        /// <summary>No status recorded. Refused.</summary>
        None = 0,

        /// <summary>Admitted on sender membership; no session, actor or cost is checked, and the body is checked for no more than what it names (a craft names a definition, a parent is noted).</summary>
        LegacyUnvalidated = 1,

        /// <summary>The receiver holds the body's session and actor equal to its own before acting.</summary>
        SessionValidated = 2
    }

    /// <summary>
    /// One legacy technology text exchange: its prefix, who sends it, what the
    /// host and a member do on receipt, what identity it carries and which
    /// command is meant to replace it. Immutable so a caller cannot edit the
    /// table.
    /// </summary>
    internal sealed class TechLegacyEventLaneRow
    {
        internal TechLegacyEventLaneRow(
            string prefix,
            string sourceConstant,
            TechLegacyEventKind kind,
            TechLegacySender sender,
            TechLegacyReceiptEffect hostEffect,
            TechLegacyReceiptEffect memberEffect,
            TechLegacyIdentity identity,
            string replacementHandler,
            TechLegacyLaneStatus status,
            bool boundsIdentifier)
        {
            Prefix = prefix;
            SourceConstant = sourceConstant;
            Kind = kind;
            Sender = sender;
            HostEffect = hostEffect;
            MemberEffect = memberEffect;
            Identity = identity;
            ReplacementHandler = replacementHandler;
            Status = status;
            BoundsIdentifier = boundsIdentifier;
        }

        /// <summary>The literal text the payload starts with, including its colon.</summary>
        public string Prefix { get; }

        /// <summary>
        /// The name the running dispatcher uses for this prefix. The receiver
        /// needs the game and cannot be referenced from here, so a test holds
        /// this name and the literal equal to the source instead.
        /// </summary>
        public string SourceConstant { get; }

        public TechLegacyEventKind Kind { get; }
        public TechLegacySender Sender { get; }
        public TechLegacyReceiptEffect HostEffect { get; }
        public TechLegacyReceiptEffect MemberEffect { get; }
        public TechLegacyIdentity Identity { get; }

        /// <summary>
        /// The host-command handler token meant to replace this exchange, or
        /// <see cref="TechLegacyEventLane.NoReplacementHandler"/> where no
        /// technology command replaces it. A name only: nothing registers or
        /// routes it here.
        /// </summary>
        public string ReplacementHandler { get; }

        public TechLegacyLaneStatus Status { get; }

        /// <summary>
        /// Whether the receiver bounds the exchange's body as an identifier
        /// (<see cref="TechLegacyEventLane.IsBoundedIdentifier"/>) before it
        /// acts. Only the craft exchange does: its body is a craft id that
        /// enters the host's unlocked list.
        /// </summary>
        public bool BoundsIdentifier { get; }
    }

    /// <summary>
    /// The closed inventory of the legacy text exchanges on the technology
    /// lane, plus the one identifier bound the running craft receiver uses.
    ///
    /// The inventory exists so the move to authenticated technology commands
    /// has one written statement of what each prefix does today, and so a new
    /// prefix cannot be added to the dispatcher without being classified. The
    /// running dispatcher consults the table for admission:
    /// <see cref="MatchAdmitted"/> names the row a text payload starts with,
    /// and an unmatched payload is refused before any state changes. The row
    /// then supplies the sender rule and whether the body is bounded as an
    /// identifier. The prefix literals are repeated here and held equal to
    /// the source by a test.
    ///
    /// <see cref="IsBoundedIdentifier"/> is the identifier bound. The dispatcher
    /// applies it for the rows that declare it, so an identifier the snapshot
    /// codec cannot encode never enters the host's unlocked list.
    /// </summary>
    internal static class TechLegacyEventLane
    {
        /// <summary>
        /// The longest identifier, in UTF-8 bytes, a technology snapshot can
        /// carry. Repeated from the snapshot codec's string bound rather than
        /// referenced, so this class stays free of the codec; a test holds the
        /// two equal.
        /// </summary>
        public const int MaximumIdentifierBytes = 1024;

        /// <summary>
        /// The longest text payload the lane admits. Repeated from the
        /// receiver's own limit and held equal to the source by a test.
        /// </summary>
        public const int MaximumPayloadBytes = 16 * 1024;

        /// <summary>The replacement column's value where no technology command replaces the exchange.</summary>
        public const string NoReplacementHandler = "-";

        /// <summary>The handler token reserved for an authenticated technology purchase.</summary>
        public const string PurchaseHandler = "technology.purchase:v1";

        /// <summary>The handler token reserved for the owner's confirmation of a technology popup.</summary>
        public const string PopupConfirmHandler = "technology.popup:confirm:v1";

        /// <summary>The number of prefixes; the table holds exactly this many rows.</summary>
        public const int Count = 7;

        // Throwing on malformed input is the point: a lenient decoder would
        // turn invalid bytes into replacement characters and classify them.
        private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);

        private static readonly TechLegacyEventLaneRow[] Rows =
        {
            // Member to host only. The host applies its own catch locally, and
            // a member that receives one discards it. The script runtime owns
            // the catch, so no technology command replaces this exchange.
            new TechLegacyEventLaneRow(
                "craft-fish-v1:", "FishingRecipeUnlockMessage.Prefix", TechLegacyEventKind.FishingRecipe,
                TechLegacySender.MemberOnly, TechLegacyReceiptEffect.HostRecipeIntent,
                TechLegacyReceiptEffect.Discarded, TechLegacyIdentity.SessionAndActor,
                NoReplacementHandler, TechLegacyLaneStatus.SessionValidated, false),
            // Sent from the native UnlockCraft postfix on whichever peer ran
            // it. Crafts are granted by scripts and by a technology's apply
            // step, so the script runtime and the purchase own the replacement.
            new TechLegacyEventLaneRow(
                "craft:", "CraftUnlockPrefix", TechLegacyEventKind.CraftUnlock,
                TechLegacySender.AnyPeer, TechLegacyReceiptEffect.NativeUnlockCraft,
                TechLegacyReceiptEffect.NativeUnlockCraft, TechLegacyIdentity.SenderOnly,
                NoReplacementHandler, TechLegacyLaneStatus.LegacyUnvalidated, true),
            // The buying peer has already paid and run the script locally; the
            // host then repeats the native unlock without a cost check and
            // notes a parent that is not unlocked. A member only remembers a
            // popup hint.
            new TechLegacyEventLaneRow(
                "tech-unlock:", "TechUnlockPrefix", TechLegacyEventKind.TechUnlock,
                TechLegacySender.AnyPeer, TechLegacyReceiptEffect.NativeUnlockTechAndApply,
                TechLegacyReceiptEffect.SnapshotConfirmedPopupHint, TechLegacyIdentity.SenderOnly,
                PurchaseHandler, TechLegacyLaneStatus.LegacyUnvalidated, false),
            // Published after a forced popup's owner commits a reveal.
            new TechLegacyEventLaneRow(
                "tech-reveal:", "TechRevealPrefix", TechLegacyEventKind.TechReveal,
                TechLegacySender.AnyPeer, TechLegacyReceiptEffect.NativeReveal,
                TechLegacyReceiptEffect.NativeReveal, TechLegacyIdentity.SenderOnly,
                PopupConfirmHandler, TechLegacyLaneStatus.LegacyUnvalidated, false),
            new TechLegacyEventLaneRow(
                "tech-presentation:", "TechPresentationPrefix", TechLegacyEventKind.TechPresentation,
                TechLegacySender.AnyPeer, TechLegacyReceiptEffect.PseudoPopup,
                TechLegacyReceiptEffect.PseudoPopup, TechLegacyIdentity.PopupId,
                PopupConfirmHandler, TechLegacyLaneStatus.LegacyUnvalidated, false),
            // Tutorials are opened by scripts; the script runtime owns them.
            new TechLegacyEventLaneRow(
                "tutorial:", "TutorialPresentationPrefix", TechLegacyEventKind.TutorialPresentation,
                TechLegacySender.AnyPeer, TechLegacyReceiptEffect.TutorialWindow,
                TechLegacyReceiptEffect.TutorialWindow, TechLegacyIdentity.SenderOnly,
                NoReplacementHandler, TechLegacyLaneStatus.LegacyUnvalidated, false),
            // The body is "tech" or "tutorial" and the popup ID of the popup
            // confirmed. Only the host announces it, after it commits a member's
            // confirmation (technology.popup:confirm:v1) or its own. A frame from
            // any other peer is refused before it is read. Only the open popup
            // with that ID advances.
            new TechLegacyEventLaneRow(
                "presentation-advance:", "PresentationAdvancePrefix", TechLegacyEventKind.PresentationAdvance,
                TechLegacySender.HostOnly, TechLegacyReceiptEffect.InvokeOwnerCallbackAndCommit,
                TechLegacyReceiptEffect.InvokeOwnerCallbackAndCommit, TechLegacyIdentity.PopupId,
                PopupConfirmHandler, TechLegacyLaneStatus.LegacyUnvalidated, false)
        };

        // Longest prefix first, so a prefix that extends another can never be
        // read as the shorter one whatever order the rows are written in.
        private static readonly int[] ClassificationOrder = BuildClassificationOrder(Rows);

        /// <summary>The row at a table position, or null outside the table.</summary>
        public static TechLegacyEventLaneRow GetRow(int index)
        {
            return index >= 0 && index < Rows.Length ? Rows[index] : null;
        }

        /// <summary>The number of rows actually held; equal to <see cref="Count"/> in a valid table.</summary>
        public static int RowCount => Rows.Length;

        /// <summary>The row for a kind, or null for None and for a value outside the enum.</summary>
        public static TechLegacyEventLaneRow Find(TechLegacyEventKind kind)
        {
            if (kind == TechLegacyEventKind.None)
                return null;
            for (int index = 0; index < Rows.Length; index++)
            {
                if (Rows[index].Kind == kind)
                    return Rows[index];
            }

            return null;
        }

        /// <summary>The row whose prefix is exactly this text, or null.</summary>
        public static TechLegacyEventLaneRow FindByPrefix(string prefix)
        {
            if (string.IsNullOrEmpty(prefix))
                return null;
            for (int index = 0; index < Rows.Length; index++)
            {
                if (string.Equals(Rows[index].Prefix, prefix, StringComparison.Ordinal))
                    return Rows[index];
            }

            return null;
        }

        /// <summary>
        /// The row a received text starts with, or null when no row admits
        /// it. Rows are tried in table order, which is the order the dispatcher
        /// has always tested them in, so the first match is the one it acts
        /// on. Each row compares its prefix with the comparison the dispatcher
        /// has always used (see <see cref="StartsWithPrefix"/>). Null text is
        /// refused.
        /// </summary>
        public static TechLegacyEventLaneRow MatchAdmitted(string text)
        {
            if (text == null)
                return null;
            for (int index = 0; index < Rows.Length; index++)
            {
                if (StartsWithPrefix(Rows[index], text))
                    return Rows[index];
            }

            return null;
        }

        /// <summary>
        /// The comparison a row's prefix is tested with. The fishing recipe and
        /// the reveal prefixes are compared ordinally; the other five are
        /// compared with the current culture, as the dispatcher always did.
        /// Changing that is the separate ordinal change named in the Classifier
        /// section, so it is held here and not decided here.
        /// </summary>
        private static bool StartsWithPrefix(TechLegacyEventLaneRow row, string text)
        {
            if (row.Kind == TechLegacyEventKind.FishingRecipe || row.Kind == TechLegacyEventKind.TechReveal)
                return text.StartsWith(row.Prefix, StringComparison.Ordinal);
            return text.StartsWith(row.Prefix, StringComparison.CurrentCulture);
        }

        /// <summary>
        /// Names the exchange a text payload belongs to and returns what
        /// follows the prefix. Refuses an absent, empty or over-long payload,
        /// bytes that are not well-formed UTF-8, and text that starts with no
        /// known prefix. A binary snapshot is refused for the last reason: no
        /// prefix starts with a snapshot version byte.
        ///
        /// A body may be empty; classification names the exchange and leaves
        /// the body's meaning to its handler. This is stricter than the
        /// running dispatcher, which decodes leniently and compares five of
        /// its prefixes with the current culture.
        /// </summary>
        public static bool TryClassify(byte[] payload, out TechLegacyEventKind kind, out string body)
        {
            kind = TechLegacyEventKind.None;
            body = null;
            if (payload == null || payload.Length == 0 || payload.Length > MaximumPayloadBytes)
                return false;

            string text;
            try
            {
                text = StrictUtf8.GetString(payload);
            }
            catch (DecoderFallbackException)
            {
                return false;
            }

            for (int position = 0; position < ClassificationOrder.Length; position++)
            {
                TechLegacyEventLaneRow row = Rows[ClassificationOrder[position]];
                if (!text.StartsWith(row.Prefix, StringComparison.Ordinal))
                    continue;
                kind = row.Kind;
                body = text.Substring(row.Prefix.Length);
                return true;
            }

            return false;
        }

        /// <summary>
        /// Whether a technology snapshot can carry this identifier: present,
        /// well-formed and at most <see cref="MaximumIdentifierBytes"/> UTF-8
        /// bytes. The bound is in bytes because the codec's is; a count of
        /// characters would admit a multi-byte identifier three times too long.
        /// </summary>
        public static bool IsBoundedIdentifier(string value)
        {
            // Every character encodes to at least one byte, so this also
            // keeps the byte count below from walking an enormous string.
            if (string.IsNullOrEmpty(value) || value.Length > MaximumIdentifierBytes)
                return false;
            try
            {
                return StrictUtf8.GetByteCount(value) <= MaximumIdentifierBytes;
            }
            catch (EncoderFallbackException)
            {
                // An unpaired surrogate has no UTF-8 form.
                return false;
            }
        }

        /// <summary>
        /// Checks the table against its own rules: exactly <see cref="Count"/>
        /// rows, every column answered, each kind and prefix used once, each
        /// prefix lower-case ASCII ending in a colon, and a replacement that is
        /// either the placeholder or a technology handler token. Returns the
        /// first broken rule in <paramref name="fault"/>.
        /// </summary>
        public static bool Validate(out string fault)
        {
            return ValidateRows(Rows, out fault);
        }

        /// <summary>A one-line count by status, for a log line or a test.</summary>
        public static string DescribeCoverage()
        {
            int unvalidated = 0;
            int validated = 0;
            for (int index = 0; index < Rows.Length; index++)
            {
                if (Rows[index].Status == TechLegacyLaneStatus.LegacyUnvalidated)
                    unvalidated++;
                else if (Rows[index].Status == TechLegacyLaneStatus.SessionValidated)
                    validated++;
            }

            return "prefixes=" + Rows.Length + " legacy-unvalidated=" + unvalidated +
                " session-validated=" + validated;
        }

        /// <summary>
        /// The rules behind <see cref="Validate"/>, applied to any row set so a
        /// test can show each rule refusing a broken table.
        /// </summary>
        internal static bool ValidateRows(TechLegacyEventLaneRow[] rows, out string fault)
        {
            fault = null;
            if (rows == null || rows.Length != Count)
            {
                fault = "row count";
                return false;
            }

            for (int index = 0; index < rows.Length; index++)
            {
                TechLegacyEventLaneRow row = rows[index];
                if (row == null)
                {
                    fault = "null row";
                    return false;
                }

                if (!IsDefined((byte)row.Kind, (byte)TechLegacyEventKind.PresentationAdvance))
                {
                    fault = "kind";
                    return false;
                }

                if (!IsPrefix(row.Prefix))
                {
                    fault = "prefix";
                    return false;
                }

                if (string.IsNullOrEmpty(row.SourceConstant))
                {
                    fault = "source constant";
                    return false;
                }

                if (!IsDefined((byte)row.Sender, (byte)TechLegacySender.HostOnly))
                {
                    fault = "sender";
                    return false;
                }

                if (!IsDefined((byte)row.HostEffect, (byte)TechLegacyReceiptEffect.Discarded) ||
                    !IsDefined((byte)row.MemberEffect, (byte)TechLegacyReceiptEffect.Discarded))
                {
                    fault = "receipt effect";
                    return false;
                }

                if (!IsDefined((byte)row.Identity, (byte)TechLegacyIdentity.PopupId))
                {
                    fault = "identity";
                    return false;
                }

                if (!IsDefined((byte)row.Status, (byte)TechLegacyLaneStatus.SessionValidated))
                {
                    fault = "status";
                    return false;
                }

                if (!IsReplacementHandler(row.ReplacementHandler))
                {
                    fault = "replacement handler";
                    return false;
                }

                // A row that claims validation must carry the identity that
                // validation needs, and a row that carries it must say so.
                if ((row.Status == TechLegacyLaneStatus.SessionValidated) !=
                    (row.Identity == TechLegacyIdentity.SessionAndActor))
                {
                    fault = "status and identity disagree";
                    return false;
                }

                for (int earlier = 0; earlier < index; earlier++)
                {
                    if (rows[earlier].Kind == row.Kind)
                    {
                        fault = "duplicate kind";
                        return false;
                    }

                    if (string.Equals(rows[earlier].Prefix, row.Prefix, StringComparison.Ordinal))
                    {
                        fault = "duplicate prefix";
                        return false;
                    }

                    if (string.Equals(rows[earlier].SourceConstant, row.SourceConstant, StringComparison.Ordinal))
                    {
                        fault = "duplicate source constant";
                        return false;
                    }
                }

                // Only the craft exchange's body is a craft id, so it is the
                // only row bounded as an identifier.
                if (row.BoundsIdentifier != (row.Kind == TechLegacyEventKind.CraftUnlock))
                {
                    fault = "identifier bound";
                    return false;
                }
            }

            return true;
        }

        /// <summary>
        /// Row positions ordered by descending prefix length; rows of equal
        /// length keep their table order so the result is deterministic.
        /// </summary>
        internal static int[] BuildClassificationOrder(TechLegacyEventLaneRow[] rows)
        {
            int[] order = new int[rows.Length];
            for (int index = 0; index < order.Length; index++)
                order[index] = index;
            for (int index = 1; index < order.Length; index++)
            {
                int moving = order[index];
                int slot = index;
                while (slot > 0 && rows[order[slot - 1]].Prefix.Length < rows[moving].Prefix.Length)
                {
                    order[slot] = order[slot - 1];
                    slot--;
                }

                order[slot] = moving;
            }

            return order;
        }

        private static bool IsDefined(byte value, byte last)
        {
            return value != 0 && value <= last;
        }

        // Lower-case ASCII letters, digits and hyphens, starting with a letter
        // and ending in one colon. Starting with a letter is what keeps a
        // prefix from ever matching a binary snapshot's version byte.
        private static bool IsPrefix(string prefix)
        {
            if (string.IsNullOrEmpty(prefix) || prefix.Length < 2 || prefix.Length > 32 ||
                prefix[prefix.Length - 1] != ':' || prefix[0] < 'a' || prefix[0] > 'z')
                return false;
            for (int index = 0; index < prefix.Length - 1; index++)
            {
                char character = prefix[index];
                bool allowed = (character >= 'a' && character <= 'z') ||
                    (character >= '0' && character <= '9') || character == '-';
                if (!allowed)
                    return false;
            }

            return true;
        }

        private static bool IsReplacementHandler(string token)
        {
            return string.Equals(token, NoReplacementHandler, StringComparison.Ordinal) ||
                string.Equals(token, PurchaseHandler, StringComparison.Ordinal) ||
                string.Equals(token, PopupConfirmHandler, StringComparison.Ordinal);
        }
    }
}
