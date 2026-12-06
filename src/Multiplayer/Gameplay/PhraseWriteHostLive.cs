using GraveyardKeeperCoop.Multiplayer.Operations;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The game-bound host side of phrase.write:v1 (note FK). The graph manifest is the one the scene-write appliers read.
    /// The campaign lists are the host's own save. The phrase unlock and the blacklist add mark the tech sync through the
    /// game's own postfixes; the removal marks it through the same helper the scene-write applier uses.
    /// </summary>
    internal sealed class PhraseWriteHostLive : IPhraseWriteHost
    {
        private readonly SceneWriteNodeIndex index = new SceneWriteNodeIndex(SceneWriteGameGraphLoader.Load);

        public bool TryReadNode(string graph, uint nodeIndex, out string kind, out SceneWriteLiteral[] literals)
        {
            return index.TryReadNode(graph, nodeIndex, out kind, out literals);
        }

        public IPhraseWriteCampaign Campaign
        {
            get
            {
                return MainGame.game_started && MainGame.me != null && MainGame.me.save != null ? new SaveCampaign() : null;
            }
        }

        private sealed class SaveCampaign : IPhraseWriteCampaign
        {
            private static GameSave Save => MainGame.me.save;

            public bool IsUnlocked(string phrase) => Save.unlocked_phrases.Contains(phrase);

            public bool IsBlacklisted(string phrase) => Save.black_list_of_phrases.Contains(phrase);

            public void UnlockPhrase(string phrase) => Save.UnlockPhrase(phrase);

            public void AddPhraseToBlackList(string phrase) => Save.AddPhraseToBlackList(phrase);

            public void RemovePhraseFromBlackList(string phrase)
            {
                StoryFlowSharedWrites.RemoveBlacklistedPhrase(Save.black_list_of_phrases, phrase,
                    () => TechSync.Instance?.MarkDirty());
            }
        }
    }
}
