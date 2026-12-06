using System;
using System.Collections.Generic;
using System.IO;
using BepInEx;
using Steamworks;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Multiplayer.Persistence;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class JoinerProfileManager
    {
        private static CSteamID GetCurrentHost()
        {
            CSteamID host = SteamLobbyManager.Instance?.GetLobbyOwner() ?? CSteamID.Nil;
            if (host != CSteamID.Nil)
                return host;

            OnlineCoopManager coop = OnlineCoopManager.Instance;
            return coop != null && !coop.IsHost
                ? coop.RemotePlayerSteamID
                : CSteamID.Nil;
        }

        private static string ResolveProfilePrefix(
            int worldSeed,
            SteamIdCharacterHandle characterHandle,
            Func<bool> isCurrent = null)
        {
            if (worldSeed < 0 || characterHandle == null ||
                characterHandle.SteamId == 0UL)
                return null;

            if (isCurrent != null && !isCurrent()) return null;
            CSteamID host = GetCurrentHost();
            if (host == CSteamID.Nil || (isCurrent != null && !isCurrent()))
                return null;

            Directory.CreateDirectory(Paths.ConfigPath);
            return Path.Combine(
                Paths.ConfigPath,
                $"gkcoop_joiner_inventory_{characterHandle.SteamId}_" +
                $"{host.m_SteamID}_{worldSeed}");
        }

        /// <summary>
        /// Reads a bounded set of retained records for an entry-refusal diagnostic.
        /// An over-budget directory yields no claim, never a partial/latest guess.
        /// A record that predates
        /// format 16 carries no claim and is skipped rather than inferred. This
        /// establishes only which revision the character was last captured at;
        /// whether that revision is an ancestor of the current head is decided by
        /// <see cref="CharacterRecordCarryForward"/> against a retained chain.
        /// </summary>
        private static CharacterRecordLineage ResolveRecordedLineage(string prefix)
        {
            if (string.IsNullOrEmpty(prefix))
                return null;

            string directory = Path.GetDirectoryName(prefix);
            string name = Path.GetFileName(prefix) + "_";
            if (string.IsNullOrEmpty(directory) ||
                string.IsNullOrEmpty(name) ||
                !Directory.Exists(directory))
            {
                return null;
            }

            var files = new List<string>();
            long remainingBytes = MaxProfileBytes;
            foreach (string file in Directory.EnumerateFiles(
                directory,
                name + "*.bin",
                SearchOption.TopDirectoryOnly))
            {
                if (files.Count >= MaxLineageDiagnosticProfiles)
                {
                    CoopMod.Logger.LogWarning(
                        "[JoinerProfile] Retained-lineage diagnostic skipped: " +
                        "profile count exceeds its inspection budget");
                    return null;
                }
                // Preflight the complete diagnostic set before parsing any item
                // trees. Retained history must not turn a refused join into an
                // unbounded main-thread scan. Include resilient-read backups.
                foreach (string candidatePath in new[] { file, file + ".backup" })
                {
                    var info = new FileInfo(candidatePath);
                    if (!info.Exists) continue;
                    if (info.Length > remainingBytes)
                    {
                        CoopMod.Logger.LogWarning(
                            "[JoinerProfile] Retained-lineage diagnostic skipped: " +
                            "profile bytes exceed its inspection budget");
                        return null;
                    }
                    remainingBytes -= info.Length;
                }
                files.Add(file);
            }
            var candidates = new List<CharacterRecordLineage>(files.Count);
            for (int i = 0; i < files.Count; i++)
            {
                JoinerProfile candidate = JoinerProfile.LoadResilient(files[i]);
                if (candidate?.Lineage != null)
                    candidates.Add(candidate.Lineage);
            }

            return CharacterRecordRecovery.TrySelectRecordedLineage(
                candidates,
                out CharacterRecordLineage recorded,
                out _)
                ? recorded
                : null;
        }

        /// <summary>
        /// Reads the campaign-head claim recorded on the local character's own
        /// record. Only the local Steam-ID character has a local record; a host
        /// never has a remote joiner's claim, so a remote actor reads NoClaim.
        /// Bounded and read-only: it uses the same prefix and inspection budgets
        /// as the entry diagnostic.
        /// <para>
        /// For an already loaded world only: it resolves the record prefix from
        /// the live <c>MainGame.me.save.dungeon_seed</c> (falling back to the
        /// active world seed). Before the selected world has loaded, as at host
        /// start, that seed is the previously loaded world's, so a caller there
        /// must not use this overload; it must resolve the prefix from the
        /// incoming world's seed and use the prefix overload below, or read
        /// NoClaim. The only caller of this overload is the running-join shadow.
        /// </para>
        /// </summary>
        internal bool TryGetRecordedReturningClaim(ulong steamId,
            out CharacterRecordLineage claim)
        {
            claim = null;
            try
            {
                if (!ReferenceEquals(Instance, this) || steamId == 0UL) return false;
                if (!SteamIdCharacterResolver.TryResolveLocal(
                        out SteamIdCharacterHandle handle, out _) ||
                    handle == null || handle.SteamId != steamId) return false;
                int worldSeed = MainGame.me?.save?.dungeon_seed ?? activeWorldSeed;
                if (worldSeed < 0) return false;
                // The record prefix resolver creates the config directory when it
                // is missing. A read-only observation must not, and no local
                // record can exist without that directory.
                if (!Directory.Exists(Paths.ConfigPath)) return false;
                string prefix = ResolveProfilePrefix(worldSeed, handle,
                    () => ReferenceEquals(Instance, this) &&
                        SteamIdCharacterResolver.IsSessionActive);
                if (string.IsNullOrEmpty(prefix)) return false;
                CharacterRecordLineage recorded = ResolveRecordedLineage(prefix);
                if (recorded == null || recorded.SteamId != steamId) return false;
                claim = recorded;
                return true;
            }
            catch (Exception)
            {
                // A shadow claim source must never throw into the join path.
                claim = null;
                return false;
            }
        }

        /// <summary>
        /// Reads a return claim from the prefix already selected for this load.
        /// The expected local character and current-session predicate fence the
        /// disk read; this overload deliberately does not consult the native
        /// save's dungeon seed, which may still describe the previous world.
        /// </summary>
        internal bool TryGetRecordedReturningClaim(string prefix,
            SteamIdCharacterHandle expectedHandle, Func<bool> isCurrent,
            out CharacterRecordLineage claim)
        {
            claim = null;
            try
            {
                if (!ReferenceEquals(Instance, this) || string.IsNullOrEmpty(prefix) ||
                    expectedHandle == null || expectedHandle.SteamId == 0UL ||
                    isCurrent == null || !isCurrent() ||
                    !SteamIdCharacterResolver.TryResolveLocal(
                        out SteamIdCharacterHandle localHandle, out _) ||
                    !ReferenceEquals(localHandle, expectedHandle) || !isCurrent())
                    return false;

                CharacterRecordLineage recorded = ResolveRecordedLineage(prefix);
                if (recorded == null || recorded.SteamId != expectedHandle.SteamId ||
                    !isCurrent() ||
                    !SteamIdCharacterResolver.TryResolveLocal(
                        out localHandle, out _) ||
                    !ReferenceEquals(localHandle, expectedHandle) || !isCurrent())
                    return false;

                claim = recorded;
                return true;
            }
            catch (Exception)
            {
                claim = null;
                return false;
            }
        }
    }
}
