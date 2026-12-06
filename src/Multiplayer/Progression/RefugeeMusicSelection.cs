using DLCRefugees;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>Native zone-music selection only; never changes state or controls audio.</summary>
    internal static class RefugeeMusicSelection
    {
        internal static bool TryGetTrack(string zoneId, RefugeeCampMusic camp,
            RefugeeCampMusicAlarich alarich, out string track)
        {
            track = null;
            if (zoneId == "refugees_camp")
            {
                switch (camp)
                {
                    case RefugeeCampMusic.Default: track = "dlc_refugee_theme"; return true;
                    case RefugeeCampMusic.Sad: track = "dlc_refugee_theme_sad"; return true;
                    case RefugeeCampMusic.Happy: track = "dlc_refugee_theme_happy"; return true;
                    default: return false;
                }
            }
            if (zoneId == "alarich_tent_inside")
            {
                switch (alarich)
                {
                    case RefugeeCampMusicAlarich.None: track = string.Empty; return true;
                    case RefugeeCampMusicAlarich.AlarichsTheme: track = "master_alarich_music"; return true;
                    default: return false;
                }
            }
            return false;
        }
    }
}
