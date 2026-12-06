using System;

namespace GraveyardKeeperCoop.Features
{
    /// <summary>
    /// A per-slot owner for a delayed native save that needs the same capture
    /// and writer-stage checks as a coordinated manual save.
    /// </summary>
    internal interface INativeSaveWriteGuard
    {
        SaveSlotData Slot { get; }

        bool IsCurrent(SaveSlotData slot, GameSave save, string stage,
            out string error);

        bool TryEnterNativeSave(SaveSlotData slot, object[] args,
            out string error);

        bool WrapNativeCompletion(object[] args, out string error);

        bool TryEnterDataWriter(SaveSlotData slot, object[] args,
            out string error);

        void RecordSerialization(GameSave save, byte[] bytes);

        void NativeEntryFinalized(Exception exception);

        void Fail(string error);
    }
}
