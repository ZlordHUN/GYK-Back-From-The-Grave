using System;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Immutable identity exposed by the menu object retained in a dialogue
    /// record. It binds the native menu operation to the same owner, actor and
    /// generation as the record, rather than trusting selection alone.
    /// </summary>
    internal interface IRetainedDialogueMenuPayload
    {
        ulong OwnerSteamId { get; }
        object OwnerActor { get; }
        ulong Generation { get; }
        object NativePayload { get; }
    }

    /// <summary>
    /// The small native UI boundary used by the production sink. Tests double
    /// these Unity-facing methods while executing the real identity checks and
    /// exact menu/bubble dispatch below.
    /// </summary>
    internal interface IRetainedDialogueNativePresentation
    {
        bool HasProtectedLocalPresentation(RetainedDialogueRecord record);
        bool IsActorAdmissionCurrent(object actor);
        bool TryEnterBubbleOwnerScope(
            RetainedDialogueRecord record,
            object bubble,
            out IDisposable scope);
        bool ShowRemoteMenu(
            ulong ownerSteamId,
            object actor,
            ulong generation,
            object nativePayload);
        bool IsRemoteMenuCurrent(
            ulong ownerSteamId,
            object actor,
            ulong generation);
        void CloseRemoteMenu(
            ulong ownerSteamId,
            object actor,
            ulong generation);
        bool HideExactBubble(object actor, object bubble);
    }

    /// <summary>
    /// Production menu and bubble sink. It checks a retained menu's exact
    /// owner/actor/generation before invoking native UI, then confirms that the
    /// expected menu is still installed after the callback returns.
    /// </summary>
    internal sealed class RetainedDialoguePresentationSink :
        IRetainedDialoguePresentationSink
    {
        private readonly IRetainedDialogueNativePresentation native;

        internal RetainedDialoguePresentationSink(
            IRetainedDialogueNativePresentation native)
        {
            this.native = native ??
                throw new ArgumentNullException(nameof(native));
        }

        public bool HasProtectedLocalPresentation(
            RetainedDialogueRecord record) =>
            native.HasProtectedLocalPresentation(record);

        public bool TryEnterBubbleOwnerScope(
            RetainedDialogueRecord record,
            object bubble,
            out IDisposable scope) =>
            native.TryEnterBubbleOwnerScope(record, bubble, out scope);

        public bool ShowMenu(
            RetainedDialogueRecord record,
            object menuPayload,
            ulong menuGeneration)
        {
            IRetainedDialogueMenuPayload menu =
                menuPayload as IRetainedDialogueMenuPayload;
            if (!IsExactMenu(record, menu, menuPayload, menuGeneration) ||
                !native.IsActorAdmissionCurrent(record.Actor))
            {
                return false;
            }

            if (!native.ShowRemoteMenu(
                    menu.OwnerSteamId,
                    record.Actor,
                    menuGeneration,
                    menu.NativePayload))
            {
                return false;
            }

            return native.IsRemoteMenuCurrent(
                menu.OwnerSteamId,
                record.Actor,
                menuGeneration);
        }

        public void CloseMenu(
            RetainedDialogueRecord record,
            object menuPayload,
            ulong menuGeneration)
        {
            IRetainedDialogueMenuPayload menu =
                menuPayload as IRetainedDialogueMenuPayload;
            if (!IsExactMenu(record, menu, menuPayload, menuGeneration))
                return;

            // Closing is cleanup, so it remains allowed after actor admission
            // revocation; exact owner/actor/generation still fences successors.
            native.CloseRemoteMenu(
                menu.OwnerSteamId,
                record.Actor,
                menuGeneration);
        }

        public bool HideBubble(RetainedDialogueRecord record, object bubble)
        {
            return record != null && bubble != null &&
                   native.IsActorAdmissionCurrent(record.Actor) &&
                   native.HideExactBubble(record.Actor, bubble);
        }

        private static bool IsExactMenu(
            RetainedDialogueRecord record,
            IRetainedDialogueMenuPayload menu,
            object exactPayload,
            ulong menuGeneration)
        {
            return record != null && menu != null && exactPayload != null &&
                   menuGeneration != 0UL &&
                   menu.OwnerSteamId == record.Owner.SteamId &&
                   ReferenceEquals(menu.OwnerActor, record.Actor) &&
                   menu.Generation == menuGeneration &&
                   ReferenceEquals(menu.NativePayload, exactPayload);
        }
    }
}
