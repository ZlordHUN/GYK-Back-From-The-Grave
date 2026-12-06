namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The native first-burial certificate drop is the personal grant the prologue
    /// quest <c>skull_talk_after_burial</c> records as a campaign event. The drop's
    /// collector gets the catalogue's own per-grant receipt at collection, so the
    /// event recorded at quest success adopts it for that character instead of
    /// granting a second certificate after the first was consumed by the burial.
    /// <para>
    /// Constants only: the native item stays in <see cref="FirstBurialCertificateDrop"/>
    /// and the campaign event stays in <see cref="StoryGrantLedger"/>.
    /// </para>
    /// </summary>
    internal static class FirstBurialCertificateGrantPolicy
    {
        internal const string ItemId = "scroll_2";
        internal const string ReceiptId = "gykmp_story_grant_prologue_first_burial_certificate";
        internal const int Count = 1;
    }
}
