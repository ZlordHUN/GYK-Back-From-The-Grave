using System;
using System.Security.Cryptography;
using System.Text;
using GraveyardKeeperCoop.Multiplayer;

namespace GraveyardKeeperCoop.Multiplayer.Operations
{
    /// <summary>
    /// The wire form of <c>technology.popup:confirm:v1</c>: the request payload,
    /// the trigger identity derived from it, and the one-byte answer. A member
    /// sends it when it closes a shared popup. The payload names the popup by
    /// its kind and its popup ID (TechPresentationPopupId). It is pure, so the
    /// portable suites can pin it without the host composition.
    /// </summary>
    internal static class TechPopupConfirmCodec
    {
        public const string ConfirmToken = TechLegacyEventLane.PopupConfirmHandler;

        /// <summary>The answer code of an accepted confirmation. It is the only accepting code.</summary>
        public const byte AcceptedCode = 1;

        /// <summary>The answer code of a refused confirmation: the popup is not open, does not match, or is already confirmed.</summary>
        public const byte RefusedCode = 2;

        public const int ResultBytes = 1;

        /// <summary>The kind byte of a technology popup.</summary>
        public const byte TechKind = 1;

        /// <summary>The kind byte of a tutorial popup.</summary>
        public const byte TutorialKind = 2;

        /// <summary>
        /// A payload is one kind byte, one length byte and the popup ID. The ID
        /// is ASCII and at most <see cref="TechPresentationPopupId.MaximumBytes"/>.
        /// </summary>
        public const int PayloadBound = 2 + TechPresentationPopupId.MaximumBytes;

        private const string ProducerDomain = "gkcoop.host-command.technology-popup-confirm.v1\0";

        private static readonly Encoding StrictAscii = new UTF8Encoding(false, true);

        public static bool TryEncodePayload(string presentationKind, string popupId, out byte[] payload)
        {
            payload = null;
            if (!TryKindByte(presentationKind, out byte kind) || !IsWellFormedPopupId(popupId, presentationKind))
                return false;

            int idBytes = popupId.Length;
            var result = new byte[2 + idBytes];
            result[0] = kind;
            result[1] = (byte)idBytes;
            for (int index = 0; index < idBytes; index++)
                result[2 + index] = (byte)popupId[index];
            payload = result;
            return true;
        }

        public static bool TryDecodePayload(byte[] payload, out string presentationKind, out string popupId)
        {
            presentationKind = null;
            popupId = null;
            if (payload == null || payload.Length < 3 || payload.Length > PayloadBound)
                return false;

            int idBytes = payload[1];
            if (idBytes < 1 || idBytes > TechPresentationPopupId.MaximumBytes || 2 + idBytes != payload.Length)
                return false;

            string kind = KindOf(payload[0]);
            if (kind == null)
                return false;

            var id = new char[idBytes];
            for (int index = 0; index < idBytes; index++)
            {
                if (payload[2 + index] > 0x7f)
                    return false;
                id[index] = (char)payload[2 + index];
            }

            var text = new string(id);
            if (!IsWellFormedPopupId(text, kind))
                return false;

            presentationKind = kind;
            popupId = text;
            return true;
        }

        public static bool TryDeriveTrigger(byte[] canonicalPayload, out ActorOperationTriggerIdentity expected)
        {
            expected = null;
            if (!TryDecodePayload(canonicalPayload, out string _, out string _))
                return false;

            byte[] domain = Encoding.ASCII.GetBytes(ProducerDomain);
            byte[] token = Encoding.ASCII.GetBytes(ConfirmToken);
            var tuple = new byte[domain.Length + token.Length + 1 + canonicalPayload.Length];
            int position = 0;
            Buffer.BlockCopy(domain, 0, tuple, position, domain.Length);
            position += domain.Length;
            Buffer.BlockCopy(token, 0, tuple, position, token.Length);
            position += token.Length;
            tuple[position++] = 0;
            Buffer.BlockCopy(canonicalPayload, 0, tuple, position, canonicalPayload.Length);

            byte[] digest;
            using (SHA256 sha = SHA256.Create())
                digest = sha.ComputeHash(tuple);

            return ActorOperationTriggerIdentity.TryCreate(ConfirmToken, digest, out expected,
                out ActorOperationFailure _);
        }

        /// <summary>The answer code of a canonical result, or false when the result is not one.</summary>
        public static bool TryReadAnswer(byte[] canonicalResult, out byte code)
        {
            code = 0;
            if (canonicalResult == null || canonicalResult.Length != ResultBytes)
                return false;
            code = canonicalResult[0];
            return code != 0;
        }

        /// <summary>The kind word a kind byte names, or null.</summary>
        internal static string KindOf(byte kind)
        {
            if (kind == TechKind) return "tech";
            if (kind == TutorialKind) return "tutorial";
            return null;
        }

        private static bool TryKindByte(string presentationKind, out byte kind)
        {
            kind = 0;
            if (presentationKind == "tech") kind = TechKind;
            else if (presentationKind == "tutorial") kind = TutorialKind;
            return kind != 0;
        }

        // A popup ID is well formed when the popup ID parser accepts it, it is
        // ASCII, and its kind is the payload's kind.
        private static bool IsWellFormedPopupId(string popupId, string presentationKind)
        {
            if (popupId == null || presentationKind == null || popupId.Length > TechPresentationPopupId.MaximumBytes)
                return false;
            for (int index = 0; index < popupId.Length; index++)
            {
                if (popupId[index] > 0x7f)
                    return false;
            }

            return TechPresentationPopupId.TryParse(popupId, out string kind, out int _, out string _) &&
                   kind == presentationKind;
        }
    }
}
