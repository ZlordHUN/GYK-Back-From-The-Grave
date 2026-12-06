using System;

namespace GraveyardKeeperCoop.Network
{
    /// <summary>
    /// Bounded receive view for world-generation frames. Callers keep the
    /// original bytes in any deferred queue and use this copied inner payload
    /// only for classification or final dispatch.
    /// </summary>
    internal static class WorldGenerationReceiveFrame
    {
        internal static bool TryGetDispatchPayload(byte[] data, int length,
            Func<WorldGenerationEnvelope, bool> isCurrent,
            out byte[] dispatchPayload,
            out WorldGenerationEnvelope envelope)
        {
            dispatchPayload = null;
            envelope = null;
            if (data == null || length < 1 || length > data.Length)
                return false;

            if (!BinaryProtocolExtensions.IsBinaryMessage(data, length))
            {
                dispatchPayload = CopyPrefix(data, length);
                return true;
            }

            Op op = (Op)data[0];
            if (op == Op.WorldGenerationEnvelope)
            {
                if (isCurrent == null ||
                    !WorldGenerationEnvelopeCodec.TryRead(data, length,
                        out WorldGenerationEnvelope candidate) ||
                    !isCurrent(candidate))
                    return false;

                byte[] inner = candidate.CopyPayload();
                if (inner.Length == 0 || inner.Length > WorldGenerationEnvelopeCodec.MaxInnerMessageBytes)
                    return false;
                envelope = candidate;
                dispatchPayload = inner;
                return true;
            }

            // World mutators never enter the native or legacy raw path. They
            // must carry the exact session and currently installed generation.
            if (WorldMessageScopePolicy.IsWorldGenerationMessage(op))
                return false;

            dispatchPayload = CopyPrefix(data, length);
            return true;
        }

        private static byte[] CopyPrefix(byte[] data, int length)
        {
            var copy = new byte[length];
            Buffer.BlockCopy(data, 0, copy, 0, length);
            return copy;
        }
    }
}
