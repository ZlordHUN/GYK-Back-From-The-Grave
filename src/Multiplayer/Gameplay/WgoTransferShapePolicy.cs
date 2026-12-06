namespace GraveyardKeeperCoop.Multiplayer
{
    // Charge the allocation the receiver actually makes, not merely the
    // sender's byte claim. Wire producers always use one fixed chunk size.
    internal static class WgoTransferShapePolicy
    {
        internal static bool IsValid(int bytes, int size, int count, int maxBytes, int wireSize) =>
            bytes > 0 && bytes <= maxBytes && size == wireSize && wireSize > 0 &&
            count == 1 + (bytes - 1) / wireSize;

        internal static bool IsValidChunk(int bytes, int size, int count, int index, int length) =>
            index >= 0 && index < count && size > 0 &&
            length == (index == count - 1 ? bytes - index * size : size);
    }
}
